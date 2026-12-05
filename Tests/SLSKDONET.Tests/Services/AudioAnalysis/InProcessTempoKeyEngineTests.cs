using System;
using Xunit;
using SLSKDONET.Services.AudioAnalysis;

namespace SLSKDONET.Tests.Services.AudioAnalysis
{
    public class InProcessTempoKeyEngineTests
    {
        private const int SampleRate = 44100;

        [Fact]
        public void DetectTempo_KickAt120Bpm_ReturnsApproximately120()
        {
            const double bpm = 120;
            const double seconds = 20;
            var signal = BuildKickSignal(bpm, seconds);

            var result = new InProcessTempoKeyEngine().Analyze(signal, SampleRate, seconds);

            Assert.NotNull(result.Rhythm);
            Assert.InRange(result.Rhythm!.Bpm, 110f, 130f);
            Assert.True(result.Rhythm.Ticks is { Length: > 0 });
            Assert.True(result.Rhythm.OnsetRate > 1.0);
        }

        [Fact]
        public void DetectKey_CMajorChord_ReturnsCMajorOrItsRelativeMinor()
        {
            const double seconds = 12;
            var signal = BuildChordSignal(new[] { 261.63, 329.63, 392.00 }, seconds);

            var result = new InProcessTempoKeyEngine().Analyze(signal, SampleRate, seconds);

            Assert.NotNull(result.Tonal);
            Assert.NotNull(result.Tonal!.KeyEdma);
            // A bare C–E–G triad is the classic relative-key ambiguity: C major and A minor share
            // the same diatonic set. Accept either, but the detected pair must be consistent.
            Assert.True(
                (result.Tonal.KeyEdma.Key == "C" && result.Tonal.KeyEdma.Scale == "major") ||
                (result.Tonal.KeyEdma.Key == "A" && result.Tonal.KeyEdma.Scale == "minor"),
                $"unexpected key: {result.Tonal.KeyEdma.Key} {result.Tonal.KeyEdma.Scale}");
            Assert.True(result.Tonal.KeyEdma.Strength > 0.5f);
        }

        [Fact]
        public void Analyze_Silence_ReturnsEmptyOutput()
        {
            var signal = new float[SampleRate * 2]; // two seconds of zeros

            var result = new InProcessTempoKeyEngine().Analyze(signal, SampleRate, 2);

            Assert.Null(result.Rhythm);
            Assert.Null(result.Tonal);
        }

        // ── #698: measured against Rekordbox's grids, these were the engine's three faults ──

        [Fact]
        public void DetectTempo_IsPreciseAndInPhase()
        {
            // The autocorrelation alone is quantised by the 512-sample hop (~1 BPM at 174);
            // the tempogram refinement must land within 0.05 BPM, with beats on the kicks.
            const double bpm = 128.0, offset = 0.25, seconds = 60;
            var signal = BuildKickSignal(bpm, seconds, offset);

            var result = new InProcessTempoKeyEngine().Analyze(signal, SampleRate, seconds);

            Assert.InRange(result.Rhythm!.Bpm, (float)bpm - 0.05f, (float)bpm + 0.05f);
            double period = 60.0 / bpm;
            double first = result.Rhythm.Ticks![0];
            double phaseError = Math.Abs(((first - offset) / period - Math.Round((first - offset) / period)) * period);
            Assert.True(phaseError < 0.02, $"first beat {first:F3}s is {phaseError * 1000:F0} ms off the kicks");
        }

        [Fact]
        public void DetectTempo_HalfTimeGroove_ReportsTheFullTempo()
        {
            // A DnB-style pattern: kick and snare at 87 BPM half-time, hi-hats at 174. The strongest
            // periodicity is the half-time one; DJ software shows these tracks at 174.
            const double seconds = 40;
            var signal = BuildKickSignal(87.0, seconds);
            int hat = (int)(SampleRate * 60.0 / 174.0);
            var rng = new Random(1);
            for (int i = 0; i < signal.Length; i++)
            {
                int p = i % hat;
                signal[i] += (float)((rng.NextDouble() * 2 - 1) * 0.3 * Math.Exp(-p / (SampleRate * 0.01)));
            }

            var result = new InProcessTempoKeyEngine().Analyze(signal, SampleRate, seconds);

            Assert.InRange(result.Rhythm!.Bpm, 172f, 176f);
        }

        [Fact]
        public void DetectKey_LoudKicks_DoNotDecideTheKey()
        {
            // With a 4096-point FFT from 27.5 Hz, kick energy around 43 Hz fell into "F" and nearly
            // every track came out F major. An A minor triad under loud kicks must stay A minor
            // (or its relative, C major).
            const double seconds = 20;
            var signal = BuildChordSignal(new[] { 220.0, 261.63, 329.63 }, seconds);
            var kicks = BuildKickSignal(124.0, seconds, frequency: 43.65);
            for (int i = 0; i < signal.Length; i++) signal[i] = 0.3f * signal[i] + kicks[i];

            var result = new InProcessTempoKeyEngine().Analyze(signal, SampleRate, seconds);

            var key = result.Tonal!.KeyEdma!;
            Assert.True(
                (key.Key == "A" && key.Scale == "minor") || (key.Key == "C" && key.Scale == "major"),
                $"unexpected key: {key.Key} {key.Scale}");
        }

        private static float[] BuildKickSignal(double bpm, double seconds, double offset = 0, double frequency = 60)
        {
            int n = (int)(SampleRate * seconds);
            var signal = new float[n];
            double beat = SampleRate * 60.0 / bpm;
            int start = (int)(offset * SampleRate);
            for (int i = 0; i < n; i++)
            {
                double t = (double)i / SampleRate;
                if (i < start) continue;
                double p = (i - start) % beat;
                double env = Math.Exp(-p / (SampleRate * 0.08));
                double kick = Math.Sin(2 * Math.PI * frequency * t) * env;
                signal[i] = (float)(kick * 0.8);
            }
            return signal;
        }

        private static float[] BuildChordSignal(double[] freqs, double seconds)
        {
            int n = (int)(SampleRate * seconds);
            var signal = new float[n];
            for (int i = 0; i < n; i++)
            {
                double t = (double)i / SampleRate;
                double v = 0;
                foreach (var f in freqs)
                    v += Math.Sin(2 * Math.PI * f * t);
                signal[i] = (float)(v / freqs.Length * 0.8);
            }
            return signal;
        }
    }
}
