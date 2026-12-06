using System;
using System.Collections.Generic;
using System.Linq;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Xunit;
using SLSKDONET.Data.Entities;
using SLSKDONET.Data.Analysis;
using SLSKDONET.Models.Stem;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Audio.Separation;
using SLSKDONET.Services.AudioAnalysis;

namespace SLSKDONET.Tests.Services.AudioAnalysis
{
    // ─────────────────────────────────────────────────────────────────────────
    // BpmDetectionService tests (Issue 1.2 / #20)
    // ─────────────────────────────────────────────────────────────────────────

    public class BpmDetectionServiceTests
    {
        private readonly BpmDetectionService _sut = new();

        [Fact]
        public void Detect_WritesBpmAndConfidence()
        {
            var output = MakeRhythmOutput(bpm: 128f, confidence: 0.9f);
            var target = new AudioFeaturesEntity();
            _sut.Detect(output, target);
            Assert.Equal(128f, target.Bpm);
            Assert.Equal(0.9f, target.BpmConfidence, precision: 5);
        }

        [Fact]
        public void Detect_NormalisesHalfTimeBpm()
        {
            // 50 bpm is below 60 → should double to 100
            var output = MakeRhythmOutput(bpm: 50f, confidence: 0.8f);
            var target = new AudioFeaturesEntity();
            _sut.Detect(output, target);
            Assert.True(target.Bpm >= 60f, $"BPM should be normalised above 60, was {target.Bpm}");
        }

        [Fact]
        public void Detect_NormalisesDoubleTimeBpm()
        {
            // 240 bpm is above 200 → should halve to 120
            var output = MakeRhythmOutput(bpm: 240f, confidence: 0.8f);
            var target = new AudioFeaturesEntity();
            _sut.Detect(output, target);
            Assert.True(target.Bpm <= 200f, $"BPM should be normalised below 200, was {target.Bpm}");
        }

        [Fact]
        public void Detect_WithHistogram_KeepsTheContinuousBpm()
        {
            // The histogram's 1-BPM bins must not replace (quantise) Essentia's direct estimate.
            float[] hist = new float[256];
            hist[173] = 100f; // peak at 174 bpm
            var output = MakeRhythmOutput(bpm: 173.93f, confidence: 0.7f, histogram: hist);
            var target = new AudioFeaturesEntity();
            _sut.Detect(output, target);
            Assert.Equal(173.93f, target.Bpm, 2);
        }

        [Fact]
        public void Detect_NoDirectBpm_FallsBackToHistogramMedian()
        {
            float[] hist = new float[256];
            hist[127] = 100f; // peak at 128 bpm
            var output = MakeRhythmOutput(bpm: 0f, confidence: 0.7f, histogram: hist);
            var target = new AudioFeaturesEntity();
            _sut.Detect(output, target);
            Assert.Equal(128f, target.Bpm);
        }

        [Fact]
        public void Detect_NullRhythm_DoesNotWriteFields()
        {
            var output = new TrackAnalysisOutput { Rhythm = null };
            var target = new AudioFeaturesEntity { Bpm = 99f };
            _sut.Detect(output, target);
            Assert.Equal(99f, target.Bpm); // unchanged
        }

        // ── Half-time correction (DnB/Jungle/breakbeat) ────────────────────
        // Thresholds/values below mirror real essentia_streaming_extractor_music output captured
        // against confirmed half-time-misdetected DnB tracks (raw BPM ~86.8, onset rate ~4.4-4.6/sec)
        // — an earlier design that additionally required bimodal BPM-histogram energy near 2x was
        // dropped after validating against real output showed that signal never actually appears;
        // this build's beat tracker fully commits to one octave and leaves no histogram trace of
        // the rejected candidate, so onset rate is the sole corroborating signal.

        [Fact]
        public void Detect_AmbiguousBandWithHighOnsetRate_CorrectsToDoubleTime()
        {
            var output = MakeRhythmOutput(bpm: 87f, confidence: 0.7f, onsetRate: 4.6f);
            var target = new AudioFeaturesEntity();

            _sut.Detect(output, target);

            Assert.InRange(target.Bpm, 170f, 182f);
            Assert.True(target.BpmConfidence < 0.7f, "Confidence should be penalised for an inferred correction");
            Assert.Contains("bpm_halftime", target.AnomaliesJson);
        }

        [Fact]
        public void Detect_AmbiguousBandWithLowOnsetRate_DoesNotCorrect()
        {
            // Onset rate too low to corroborate a genuine breakbeat pattern — must not flip a
            // genuinely slow track that happens to land in the same ambiguous BPM band.
            var output = MakeRhythmOutput(bpm: 87f, confidence: 0.7f, onsetRate: 2.0f);
            var target = new AudioFeaturesEntity();

            _sut.Detect(output, target);

            Assert.InRange(target.Bpm, 82f, 92f);
            Assert.Equal("[]", target.AnomaliesJson);
        }

        [Fact]
        public void Detect_CandidateOutsideHalfTimeBand_NeverInvokesCorrection()
        {
            // Even with a dense onset rate, a candidate outside [70,95] must never be corrected.
            var output = MakeRhythmOutput(bpm: 128f, confidence: 0.7f, onsetRate: 6.0f);
            var target = new AudioFeaturesEntity();

            _sut.Detect(output, target);

            Assert.InRange(target.Bpm, 120f, 135f);
            Assert.Equal("[]", target.AnomaliesJson);
        }

        [Fact]
        public void Detect_ZeroBpmConfidence_FallsBackToHistogramFirstPeakWeight()
        {
            // The real essentia_streaming_extractor_music build never populates bpm_confidence
            // (confirmed against real output) — Detect must fall back to the histogram's
            // winning-peak weight instead of silently reporting confidence 0 for every track.
            var output = MakeRhythmOutput(bpm: 128f, confidence: 0f, histogramFirstPeakWeight: 0.6f);
            var target = new AudioFeaturesEntity();

            _sut.Detect(output, target);

            Assert.True(target.BpmConfidence > 0f, "Confidence should fall back to the histogram peak weight, not stay 0");
        }

        [Fact]
        public void Detect_ZeroBpmConfidenceAndZeroFirstPeakWeight_FallsBackToSelfComputedHistogramConcentration()
        {
            // Observed real-world Essentia quirk: bpm_histogram_first_peak_weight itself can be 0
            // even when the histogram clearly shows a dominant peak. Detect must fall back further
            // to a self-computed concentration (winning bin weight / total mass) rather than
            // silently reporting confidence 0.
            var hist = new float[200];
            hist[172] = 0.563f; // dominant peak at 173 bpm
            hist[178] = 0.048f;
            var output = MakeRhythmOutput(bpm: 172f, confidence: 0f, histogram: hist, histogramFirstPeakWeight: 0f);
            var target = new AudioFeaturesEntity();

            _sut.Detect(output, target);

            Assert.True(target.BpmConfidence > 0.5f, "Confidence should reflect the histogram's real concentration, not stay 0");
        }

        private static TrackAnalysisOutput MakeRhythmOutput(float bpm, float confidence,
            float[]? histogram = null, float onsetRate = 0f, float histogramFirstPeakWeight = 0f)
            => new()
            {
                Rhythm = new RhythmData
                {
                    Bpm           = bpm,
                    BpmConfidence = confidence,
                    BpmHistogram  = histogram,
                    OnsetRate     = onsetRate,
                    BpmHistogramFirstPeakWeight = histogramFirstPeakWeight,
                }
            };
    }

    // ─────────────────────────────────────────────────────────────────────────
    // KeyDetectionService tests (Issue 1.3 / #21)
    // ─────────────────────────────────────────────────────────────────────────

    public class KeyDetectionServiceTests
    {
        private readonly KeyDetectionService _sut = new();

        [Theory]
        [InlineData("C",  "major", "8B")]
        [InlineData("A",  "minor", "8A")]
        [InlineData("G",  "major", "9B")]
        [InlineData("F#", "minor", "11A")]
        [InlineData("Db", "major", "3B")]
        public void ToCamelotKey_ReturnsCorrectCode(string key, string scale, string expected)
        {
            Assert.Equal(expected, KeyDetectionService.ToCamelotKey(key, scale));
        }

        [Fact]
        public void Detect_WritesKeyScaleCamelot()
        {
            var output = MakeKeyOutput(edmaKey: "C", edmaScale: "major", edmaStrength: 0.85f);
            var target = new AudioFeaturesEntity();
            _sut.Detect(output, target);
            Assert.Equal("C",     target.Key);
            Assert.Equal("major", target.Scale);
            Assert.Equal("8B",    target.CamelotKey);
            Assert.Equal(0.85f,   target.KeyConfidence, precision: 5);
        }

        [Fact]
        public void Detect_PrefersEdmaOverKrumhanslWhenStronger()
        {
            var output = new TrackAnalysisOutput
            {
                Tonal = new TonalData
                {
                    KeyEdma       = new KeyData { Key = "A", Scale = "minor", Strength = 0.9f },
                    KeyKrumhansl  = new KeyData { Key = "C", Scale = "major", Strength = 0.5f },
                }
            };
            var target = new AudioFeaturesEntity();
            _sut.Detect(output, target);
            Assert.Equal("A", target.Key);
        }

        [Fact]
        public void Detect_FallsBackToKrumhanslWhenEdmaMissing()
        {
            var output = new TrackAnalysisOutput
            {
                Tonal = new TonalData
                {
                    KeyEdma      = null,
                    KeyKrumhansl = new KeyData { Key = "G", Scale = "major", Strength = 0.7f },
                }
            };
            var target = new AudioFeaturesEntity();
            _sut.Detect(output, target);
            Assert.Equal("G", target.Key);
        }

        [Fact]
        public void Detect_NullTonal_DoesNotWriteFields()
        {
            var output = new TrackAnalysisOutput { Tonal = null };
            var target = new AudioFeaturesEntity { Key = "original" };
            _sut.Detect(output, target);
            Assert.Equal("original", target.Key);
        }

        [Fact]
        public void ToOpenKey_ReturnsCorrectCode()
        {
            Assert.Equal("1d", KeyDetectionService.ToOpenKey("C", "major"));
            Assert.Equal("1m", KeyDetectionService.ToOpenKey("A", "minor"));
        }

        private static TrackAnalysisOutput MakeKeyOutput(string edmaKey, string edmaScale,
            float edmaStrength)
            => new()
            {
                Tonal = new TonalData
                {
                    KeyEdma      = new KeyData { Key = edmaKey, Scale = edmaScale,
                                                  Strength = edmaStrength },
                    KeyKrumhansl = new KeyData { Key = "X", Scale = "major", Strength = 0.0f },
                }
            };
    }

    // ─────────────────────────────────────────────────────────────────────────
    // EnergyScorer: one fixed-scale energy score (#697)
    // ─────────────────────────────────────────────────────────────────────────

    public class EnergyScorerTests
    {
        private const int Rate = 44100;

        [Fact]
        public void QuietPad_ScoresLow_AndWellBelowALoudKickTrack()
        {
            var pad = Sine(220, seconds: 20, amplitude: 0.03f);
            var club = KicksAndNoise(seconds: 20, amplitude: 0.9f);

            var calm = EnergyScorer.Score(pad, 1, Rate);
            var intense = EnergyScorer.Score(club, 1, Rate);

            Assert.NotNull(calm);
            Assert.NotNull(intense);
            Assert.InRange(calm!.Score, 1, 3);
            Assert.True(intense!.Score >= calm.Score + 3, $"loud kick track {intense.Score} vs quiet pad {calm.Score}");
            Assert.Equal(intense.Score, Math.Clamp((int)Math.Round(intense.Energy * 10, MidpointRounding.AwayFromZero), 1, 10));
        }

        [Fact]
        public void Score_IsFixedScale_AnchorsMapToOneAndTen()
        {
            var lowest = new EnergyFeatures(-40, 0.0, 0, 0, 100, 0.0);
            var highest = new EnergyFeatures(0, 1.0, 10, 10, 9000, 1.0);

            Assert.Equal(1, EnergyScorer.Score(lowest).Score);
            Assert.Equal(10, EnergyScorer.Score(highest).Score);
            // Same features, same score: nothing depends on other tracks or on call order.
            Assert.Equal(EnergyScorer.Score(highest), EnergyScorer.Score(highest) with { });
        }

        [Fact]
        public void SilenceOrTooShort_ReturnsNull()
        {
            var silence = new float[Rate * 5];
            Assert.Null(EnergyScorer.Score(silence, 1, Rate));
            var blip = Sine(440, seconds: 0.05, amplitude: 0.5f);
            Assert.Null(EnergyScorer.Score(blip, 1, Rate));
        }

        [Fact]
        public void Streaming_InAnyChunkSize_GivesTheSameScoreAsOneShot()
        {
            // Stereo, so the mono mix-down and a chunk ending mid-frame are both exercised.
            var mono = KicksAndNoise(seconds: 15, amplitude: 0.7f);
            var stereo = new float[mono.Length * 2];
            for (int i = 0; i < mono.Length; i++) { stereo[2 * i] = mono[i]; stereo[2 * i + 1] = mono[i] * 0.8f; }

            var oneShot = EnergyScorer.Score(stereo, 2, Rate)!;
            var acc = new EnergyScorer.Accumulator(Rate, 2);
            var rng = new Random(3);
            for (int pos = 0; pos < stereo.Length;)
            {
                int n = Math.Min(rng.Next(1, 5000), stereo.Length - pos);
                acc.Add(stereo.AsSpan(pos, n));
                pos += n;
            }
            var chunked = acc.Finish()!;

            Assert.Equal(oneShot.Features, chunked.Features);
            Assert.Equal(oneShot.LevelCurve, chunked.LevelCurve);
            Assert.Equal(15, chunked.LevelCurve.Count);
        }

        [Fact]
        public void LevelCurve_PutsAQuietBreakOnTheSameScale_BelowTheLoudPart()
        {
            // 10 s club, 10 s near-silent pad, 10 s club.
            var club = KicksAndNoise(seconds: 10, amplitude: 0.9f);
            var pad = Sine(220, seconds: 10, amplitude: 0.01f);
            var track = club.Concat(pad).Concat(club).ToArray();

            var score = EnergyScorer.Score(track, 1, Rate)!;
            int loud = EnergyScorer.SectionScore(score.LevelCurve, 0, 10)!.Value;
            int quiet = EnergyScorer.SectionScore(score.LevelCurve, 10, 20)!.Value;

            Assert.Equal(30, score.LevelCurve.Count);
            Assert.True(quiet < loud, $"break {quiet} vs drop {loud}");
            // The loud part scores like the track does: the track's score is its loud body.
            Assert.InRange(loud, score.Score - 1, score.Score + 1);
        }

        [Fact]
        public void SectionScores_ReadTheCurve_AndRefuseSectionsPastIt()
        {
            var curve = new[] { 0.2f, 0.2f, 0.3f, 0.3f, 0.6f, 0.7f, 0.7f, 0.6f };

            Assert.Equal(new[] { 3, 7 }, EnergyScorer.SectionScores(curve, new[] { (0.0, 4.0), (4.0, 8.0) }));
            Assert.Equal(1, EnergyScorer.SectionScore(new[] { 0f, 0f }, 0, 2));            // silence is 1, never 0
            Assert.Null(EnergyScorer.SectionScores(curve, new[] { (0.0, 4.0), (9.0, 12.0) })); // past the end
            Assert.Null(EnergyScorer.SectionScores(Array.Empty<float>(), new[] { (0.0, 4.0) })); // old-scale row
        }

        [Fact]
        public void LevelCurve_RoundTripsThroughItsStoredForm()
        {
            var curve = new[] { 0.25f, 0.5f, 1f, 0f };
            var json = EnergyScorer.SerializeLevelCurve(curve);

            Assert.Equal("[0.25,0.5,1,0]", json);
            Assert.Equal(curve, EnergyScorer.ParseLevelCurve(json));
            Assert.Equal("[]", EnergyScorer.SerializeLevelCurve(null));
            Assert.Empty(EnergyScorer.ParseLevelCurve(null));
            Assert.Throws<System.Text.Json.JsonException>(() => EnergyScorer.ParseLevelCurve("not json"));
        }

        [Fact]
        public void AnalysisPage_SectionScoredOne_IsDrawnLow()
        {
            var points = SLSKDONET.ViewModels.AnalysisPageViewModel.ParseSegmentedEnergyPoints("[1,5,10]", Array.Empty<double>());
            Assert.Equal(new[] { 0.1, 0.5, 1.0 }, points);
        }

        private static float[] Sine(double freq, double seconds, float amplitude)
        {
            var x = new float[(int)(Rate * seconds)];
            for (int i = 0; i < x.Length; i++) x[i] = amplitude * (float)Math.Sin(2 * Math.PI * freq * i / Rate);
            return x;
        }

        private static float[] KicksAndNoise(double seconds, float amplitude)
        {
            var rng = new Random(7);
            var x = new float[(int)(Rate * seconds)];
            int beat = (int)(Rate * 60.0 / 128.0);
            for (int i = 0; i < x.Length; i++)
            {
                int p = i % beat;
                double kick = Math.Sin(2 * Math.PI * 55 * i / Rate) * Math.Exp(-p / (Rate * 0.12));
                double hiss = (rng.NextDouble() * 2 - 1) * 0.5;
                x[i] = (float)Math.Clamp(amplitude * (0.8 * kick + hiss), -1, 1);
            }
            return x;
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // DemucsModelManager tests (Issue 3.1 / #28)
    // ─────────────────────────────────────────────────────────────────────────

    public class DemucsModelManagerTests
    {
        [Fact]
        public void ModelTag_WhenMissing_ReturnsPlaceholder()
        {
            var mgr = new DemucsModelManager(customModelPath: "/nonexistent/path/demucs.onnx");
            Assert.StartsWith("demucs-4s-missing", mgr.ModelTag);
        }

        [Fact]
        public void IsAvailable_WhenMissing_ReturnsFalse()
        {
            var mgr = new DemucsModelManager(customModelPath: "/nonexistent/path/demucs.onnx");
            Assert.False(mgr.IsAvailable);
        }

        [Fact]
        public void ModelFileName_IsCorrect()
        {
            Assert.Equal("demucs-4s.onnx", DemucsModelManager.ModelFileName);
        }

        [Fact]
        public void GetUserModelDirectory_OnlyReturnsThePath()
        {
            string expected = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Antigravity", "Models");
            bool existed = System.IO.Directory.Exists(expected);

            Assert.Equal(expected, DemucsModelManager.GetUserModelDirectory());
            Assert.Equal(existed, System.IO.Directory.Exists(expected)); // looking a path up doesn't create it
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // StemMixerService tests (Issue 3.3 / #30)
    // ─────────────────────────────────────────────────────────────────────────

    public class StemMixerServiceTests
    {
        private static WaveFormat Fmt => WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);

        [Fact]
        public void AddStem_RegisteredStemAppearsInList()
        {
            var mixer = new StemMixerService(Fmt);
            mixer.AddStem(StemType.Drums, new SilentProvider(Fmt));
            Assert.Contains(StemType.Drums, mixer.RegisteredStems);
        }

        [Fact]
        public void RemoveStem_StemNoLongerInList()
        {
            var mixer = new StemMixerService(Fmt);
            mixer.AddStem(StemType.Vocals, new SilentProvider(Fmt));
            mixer.RemoveStem(StemType.Vocals);
            Assert.DoesNotContain(StemType.Vocals, mixer.RegisteredStems);
        }

        [Fact]
        public void Mute_MutedStemProducesSilence()
        {
            var mixer = new StemMixerService(Fmt);
            var drums = new ConstantProvider(Fmt, 0.5f);
            mixer.AddStem(StemType.Drums, drums);
            mixer.SetMute(StemType.Drums, true);

            var buf = new float[256];
            mixer.Read(buf, 0, buf.Length);
            Assert.All(buf, s => Assert.Equal(0f, s, precision: 5));
        }

        [Fact]
        public void Solo_OnlySoloedStemIsAudible()
        {
            var mixer = new StemMixerService(Fmt);
            mixer.AddStem(StemType.Drums,  new ConstantProvider(Fmt, 0.5f));
            mixer.AddStem(StemType.Vocals, new ConstantProvider(Fmt, 0.3f));
            mixer.SetSolo(StemType.Drums, true);

            // After soloing drums, vocals should be silent
            Assert.True(mixer.IsMuted(StemType.Vocals) || !mixer.IsSoloed(StemType.Vocals));
            Assert.True(mixer.IsSoloed(StemType.Drums));
        }

        [Fact]
        public void SetGain_Unity_VolumeIsOne()
        {
            var mixer = new StemMixerService(Fmt);
            mixer.AddStem(StemType.Bass, new SilentProvider(Fmt));
            mixer.SetGain(StemType.Bass, 0f); // 0 dB = unity
            Assert.Equal(0f, mixer.GetGain(StemType.Bass), precision: 5);
        }

        [Fact]
        public void Read_NoStems_ReturnsSilence()
        {
            var mixer = new StemMixerService(Fmt);
            var buf   = new float[256];
            int read  = mixer.Read(buf, 0, buf.Length);
            Assert.Equal(256, read);
            Assert.All(buf, s => Assert.Equal(0f, s, precision: 5));
        }
    }

    // ─── test helpers ────────────────────────────────────────────────────────

    /// <summary>ISampleProvider that outputs a constant float value.</summary>
    internal sealed class ConstantProvider : ISampleProvider
    {
        private readonly float _value;
        public WaveFormat WaveFormat { get; }
        public ConstantProvider(WaveFormat fmt, float value)
        { WaveFormat = fmt; _value = value; }
        public int Read(float[] buffer, int offset, int count)
        { Array.Fill(buffer, _value, offset, count); return count; }
    }

    /// <summary>ISampleProvider that outputs silence.</summary>
    internal sealed class SilentProvider : ISampleProvider
    {
        public WaveFormat WaveFormat { get; }
        public SilentProvider(WaveFormat fmt) => WaveFormat = fmt;
        public int Read(float[] buffer, int offset, int count)
        { Array.Clear(buffer, offset, count); return count; }
    }
}
