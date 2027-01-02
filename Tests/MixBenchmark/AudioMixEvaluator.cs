using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NAudio.Dsp;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Services;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Transitions;

namespace MixBenchmark;

/// <summary>
/// MX0 Part B (#599): offline audio-level scoring of Auto-Mix transitions.
/// Renders each beat-matched pair through the ACTUAL live MX1 chain —
/// <see cref="AutoMixBusSampleProvider"/>, <see cref="AudioPlayerService.VariSpeedSampleProvider"/>,
/// <see cref="AudioPlayerService.ThreeBandGainProvider"/>, <see cref="AutoMixBusSampleProvider.BuildRegion"/>,
/// and <see cref="AudioPlayerService.ComputeDeckGain"/> — and measures:
///   1. Beat alignment: kick-onset (&lt;150 Hz) cross-correlation offset between the two decks (ms);
///   2. Loudness: 3-second short-term K-weighted LUFS dip and bump across the overlap vs outgoing body (dB);
///   3. Clipping: samples exceeding 0 dBFS (|x| &gt; 1.0) and peak dBFS.
/// </summary>
internal static class AudioMixEvaluator
{
    private const int BusRate = 44100;
    private const int BusChannels = 2;

    public sealed record AudioPairScore(
        string PairLabel,
        double KickOffsetMs,
        double KickCorrelation,
        double PostEqKickOffsetMs,
        double BroadbandOffsetMs,
        double BroadbandCorrelation,
        double MaxDipDb,
        double MaxBumpDb,
        int ClippedSamples,
        double PeakDbfs);

    public static AudioPairScore? EvaluatePair(
        PlaylistTrackEntity outgoing,
        PlaylistTrackEntity incoming,
        PlaybackTransitionDecision decision,
        AudioFeaturesEntity? outFeatures,
        AudioFeaturesEntity? inFeatures,
        bool loudnessNormalizationEnabled = false,
        double targetLufs = -14.0)
    {
        if (decision.Path == PlaybackTransitionPath.EchoOutFallback) return null;
        if (string.IsNullOrWhiteSpace(outgoing.ResolvedFilePath) || !File.Exists(outgoing.ResolvedFilePath)) return null;
        if (string.IsNullOrWhiteSpace(incoming.ResolvedFilePath) || !File.Exists(incoming.ResolvedFilePath)) return null;
        if (decision.SourceTriggerSeconds is not double srcStart || decision.TargetTriggerSeconds is not double tgtStart) return null;

        double srcBpm = decision.OutgoingBpm is > 0 ? decision.OutgoingBpm.Value : (outgoing.BPM ?? outFeatures?.Bpm ?? 0);
        double tgtBpm = decision.IncomingBpm > 0 ? decision.IncomingBpm : (incoming.BPM ?? inFeatures?.Bpm ?? 0);
        if (srcBpm <= 0 || tgtBpm <= 0) return null;

        double overlapSec = Math.Max(2.0, decision.Model.DurationBeats * 60.0 / srcBpm);
        double tempoRatio = AudioPlayerService.TempoSyncRatio(srcBpm, tgtBpm); // (outgoing, incoming), as the player
        if (tempoRatio <= 0) tempoRatio = 1.0;

        float outGain = AudioPlayerService.ComputeDeckGain(loudnessNormalizationEnabled, targetLufs, outFeatures?.LoudnessLUFS);
        float inGain = AudioPlayerService.ComputeDeckGain(loudnessNormalizationEnabled, targetLufs, inFeatures?.LoudnessLUFS);

        try
        {
            using var readerA = new AudioFileReader(outgoing.ResolvedFilePath);
            using var readerB = new AudioFileReader(incoming.ResolvedFilePath);

            // 1. Measure outgoing body short-term LUFS (up to 12 s before sourceTrigger) using the
            //    exact same deck chain and loudness gain as live playback.
            double bodyStart = Math.Max(0, srcStart - 12.0);
            double bodyDur = Math.Max(3.0, srcStart - bodyStart);
            if (bodyStart + bodyDur > readerA.TotalTime.TotalSeconds)
                bodyDur = Math.Max(0, readerA.TotalTime.TotalSeconds - bodyStart);
            if (bodyDur < 3.0) return null;

            ExactSeek.Seek(readerA, outgoing.ResolvedFilePath, bodyStart);
            var bodyBus = new AutoMixBusSampleProvider(BusRate);
            var (bodyDeck, _, _) = BuildLiveDeck(bodyBus, readerA, speed: 1.0, loudnessGain: outGain, captureRaw: false);
            bodyBus.SetActiveDeck(bodyDeck);
            float[] bodyStereo = RenderSamples(bodyBus, (int)(bodyDur * BusRate) * BusChannels);
            var bodyLufsWindows = ShortTermLufsSeries(bodyStereo, BusRate);
            if (bodyLufsWindows.Count == 0) return null;
            double bodyLufs = Median(bodyLufsWindows);
            if (double.IsNaN(bodyLufs) || bodyLufs < -60.0) return null;

            // 2. Render the overlap through the LIVE AutoMixBusSampleProvider (including BuildRegion,
            //    TransitionEngine.CalculateAutomation, ThreeBandGainProvider EQ, and bus output stage).
            double maxOverlapA = Math.Max(0, readerA.TotalTime.TotalSeconds - srcStart);
            double maxOverlapB = Math.Max(0, (readerB.TotalTime.TotalSeconds - tgtStart) / tempoRatio);
            double actualOverlap = Math.Min(overlapSec, Math.Min(maxOverlapA, maxOverlapB));
            if (actualOverlap < 3.0) return null;

            ExactSeek.Seek(readerA, outgoing.ResolvedFilePath, srcStart);
            ExactSeek.Seek(readerB, incoming.ResolvedFilePath, tgtStart);

            var mixBus = new AutoMixBusSampleProvider(BusRate);
            int totalFrames = (int)(actualOverlap * BusRate);
            int totalSamples = totalFrames * BusChannels;

            var (deckA, rawTapA, postTapA) = BuildLiveDeck(mixBus, readerA, speed: 1.0, loudnessGain: outGain, captureRaw: true, capacitySamples: totalSamples);
            var (deckB, rawTapB, postTapB) = BuildLiveDeck(mixBus, readerB, speed: tempoRatio, loudnessGain: inGain, captureRaw: true, capacitySamples: totalSamples);

            mixBus.SetActiveDeck(deckA, initialRenderedFrames: 0);
            mixBus.ScheduleTransition(new ScheduledMixTransition
            {
                Incoming = deckB,
                StartFrame = 0,
                DurationFrames = totalFrames,
                Region = AutoMixBusSampleProvider.BuildRegion(decision.Model, totalFrames),
                PresetName = decision.PresetName,
                DurationSeconds = actualOverlap,
            });

            float[] mix = RenderSamples(mixBus, totalSamples);
            int frames = mix.Length / BusChannels;
            if (frames < BusRate * 3) return null;

            int clipped = 0;
            float peak = 0f;
            for (int i = 0; i < mix.Length; i++)
            {
                float a = Math.Abs(mix[i]);
                if (a > peak) peak = a;
                if (a > 1.0f) clipped++;
            }

            // 3. Short-term LUFS dip / bump across the overlap vs outgoing body.
            var mixLufs = ShortTermLufsSeries(mix, BusRate);
            if (mixLufs.Count == 0) return null;
            double maxDip = mixLufs.Min() - bodyLufs;
            double maxBump = mixLufs.Max() - bodyLufs;

            // 4. Beat/kick onset cross-correlation over the middle 60% of the overlap:
            //    - Pre-EQ tap (true tempo-synced deck audio before bass-swap EQ cuts one deck's kick)
            //    - Post-EQ tap (previous measurement, kept for comparison)
            //    - Broadband percussive onset (works even when one deck is in a kick-less intro/outro)
            double beatSec = 60.0 / srcBpm;
            int rawFrames = Math.Min(rawTapA!.WrittenSamples, rawTapB!.WrittenSamples) / BusChannels;
            int postFrames = Math.Min(postTapA!.WrittenSamples, postTapB!.WrittenSamples) / BusChannels;
            var (kickOffsetMs, kickCorr) = EstimateOnsetOffsetMs(rawTapA.Buffer, rawTapB.Buffer, rawFrames, BusRate, beatSec, lowPassOnly: true);
            var (postEqKickOffsetMs, _) = EstimateOnsetOffsetMs(postTapA.Buffer, postTapB.Buffer, postFrames, BusRate, beatSec, lowPassOnly: true);
            var (broadbandOffsetMs, broadbandCorr) = EstimateOnsetOffsetMs(rawTapA.Buffer, rawTapB.Buffer, rawFrames, BusRate, beatSec, lowPassOnly: false);
            double peakDbfs = peak > 1e-9f ? 20.0 * Math.Log10(peak) : -96.0;

            return new AudioPairScore(
                $"{outgoing.Artist} - {outgoing.Title} -> {incoming.Artist} - {incoming.Title}",
                kickOffsetMs,
                kickCorr,
                postEqKickOffsetMs,
                broadbandOffsetMs,
                broadbandCorr,
                maxDip,
                maxBump,
                clipped,
                peakDbfs);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or FormatException or NAudio.MmException)
        {
            Console.Error.WriteLine($"  [audio skip] {outgoing.Title} -> {incoming.Title}: {ex.Message}");
            return null;
        }
    }

    private static (MixBusDeck Deck, TapSampleProvider? PreEqTap, TapSampleProvider? PostEqTap) BuildLiveDeck(
        AutoMixBusSampleProvider bus,
        AudioFileReader reader,
        double speed,
        float loudnessGain,
        bool captureRaw,
        int capacitySamples = 0)
    {
        var sampleChannel = new SampleChannel(reader, true);
        var variSpeed = new AudioPlayerService.VariSpeedSampleProvider(sampleChannel) { Speed = (float)speed };
        ISampleProvider adaptedPreEq = bus.AdaptToBusFormat(variSpeed);

        TapSampleProvider? preEqTap = null;
        if (captureRaw)
        {
            preEqTap = new TapSampleProvider(adaptedPreEq, capacitySamples);
            adaptedPreEq = preEqTap;
        }

        var eq = new AudioPlayerService.ThreeBandGainProvider(adaptedPreEq);
        var gain = new VolumeSampleProvider(eq) { Volume = loudnessGain };
        ISampleProvider output = gain;

        TapSampleProvider? postEqTap = null;
        if (captureRaw)
        {
            postEqTap = new TapSampleProvider(output, capacitySamples);
            output = postEqTap;
        }

        var deck = new MixBusDeck
        {
            Source = output,
            Gain = gain,
            Eq = eq,
            LoudnessGain = loudnessGain,
        };
        return (deck, preEqTap, postEqTap);
    }

    private sealed class TapSampleProvider : ISampleProvider
    {
        private readonly ISampleProvider _source;
        public float[] Buffer { get; }
        public int WrittenSamples { get; private set; }
        public WaveFormat WaveFormat => _source.WaveFormat;

        public TapSampleProvider(ISampleProvider source, int capacitySamples)
        {
            _source = source;
            Buffer = new float[capacitySamples];
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int n = _source.Read(buffer, offset, count);
            int copy = Math.Min(n, Buffer.Length - WrittenSamples);
            if (copy > 0)
            {
                Array.Copy(buffer, offset, Buffer, WrittenSamples, copy);
                WrittenSamples += copy;
            }
            return n;
        }
    }

    private static float[] RenderSamples(ISampleProvider provider, int totalSamples)
    {
        var output = new float[totalSamples];
        int filled = 0;
        while (filled < totalSamples)
        {
            int n = provider.Read(output, filled, Math.Min(4096, totalSamples - filled));
            if (n <= 0) break;
            filled += n;
        }
        if (filled < totalSamples) Array.Resize(ref output, filled);
        return output;
    }

    /// <summary>3-second sliding window (0.5 s hop) K-weighted short-term LUFS series (ITU-R BS.1770).</summary>
    private static List<double> ShortTermLufsSeries(float[] stereo, int sampleRate)
    {
        int frames = stereo.Length / 2;
        int winFrames = sampleRate * 3;
        int hopFrames = sampleRate / 2;
        if (frames < winFrames) return new List<double>();

        // ITU-R BS.1770 K-weighting: high-shelf (+4 dB @ 1681 Hz) + high-pass (38 Hz).
        var hpL = BiQuadFilter.HighPassFilter(sampleRate, 38f, 0.5f);
        var hpR = BiQuadFilter.HighPassFilter(sampleRate, 38f, 0.5f);
        var shelfL = BiQuadFilter.HighShelf(sampleRate, 1681f, 0.707f, 4.0f);
        var shelfR = BiQuadFilter.HighShelf(sampleRate, 1681f, 0.707f, 4.0f);

        var sq = new double[frames];
        for (int f = 0; f < frames; f++)
        {
            float l = shelfL.Transform(hpL.Transform(stereo[f * 2]));
            float r = shelfR.Transform(hpR.Transform(stereo[f * 2 + 1]));
            sq[f] = l * l + r * r;
        }

        var prefix = new double[frames + 1];
        for (int f = 0; f < frames; f++) prefix[f + 1] = prefix[f] + sq[f];

        var series = new List<double>();
        for (int start = 0; start + winFrames <= frames; start += hopFrames)
        {
            double meanSq = (prefix[start + winFrames] - prefix[start]) / winFrames;
            if (meanSq > 1e-12)
                series.Add(-0.691 + 10.0 * Math.Log10(meanSq));
        }
        return series;
    }

    /// <summary>
    /// Measures true audio beat alignment between Deck A and Deck B over the overlap by folding
    /// each deck's pre-EQ onset envelope modulo one beat (<paramref name="beatSec"/>) into a
    /// high-SNR single-beat profile (2 ms bins) and circularly cross-correlating the two profiles.
    /// Folding averages ~30–60 beats together, eliminating false lags from breakdowns, syncopated
    /// breakbeats, and uncentered-cosine noise. Returns (|lag| in ms within ±half-beat, Pearson r).
    /// </summary>
    private static (double OffsetMs, double Correlation) EstimateOnsetOffsetMs(
        float[] stereoA, float[] stereoB, int frames, int sampleRate, double beatSec, bool lowPassOnly)
    {
        int startFrame = (int)(frames * 0.15);
        int endFrame = (int)(frames * 0.85);
        int hop = Math.Max(1, (int)Math.Round(sampleRate * 0.002));
        double hopMs = hop * 1000.0 / sampleRate; // the real hop: 2 ms exactly would smear a long overlap
        int bins = (endFrame - startFrame) / hop;
        if (bins < 128 || beatSec <= 0.1) return (0, 0);

        double[] envA = OnsetEnvelope(stereoA, startFrame, bins, hop, sampleRate, lowPassOnly);
        double[] envB = OnsetEnvelope(stereoB, startFrame, bins, hop, sampleRate, lowPassOnly);

        // Smooth with a 3-bin (6 ms) triangular kernel so 2 ms jitter doesn't split a kick attack.
        Smooth3(envA);
        Smooth3(envB);

        // Fold both onset envelopes modulo 1 beat into a circular beat profile.
        int beatBins = Math.Clamp((int)Math.Round((beatSec * 1000.0) / hopMs), 32, 500);
        double[] profA = FoldModuloBeat(envA, beatBins, hopMs, beatSec * 1000.0);
        double[] profB = FoldModuloBeat(envB, beatBins, hopMs, beatSec * 1000.0);

        // Zero-mean (Pearson) circular cross-correlation over all lags in [-beatBins/2, +beatBins/2].
        double meanA = profA.Average();
        double meanB = profB.Average();
        for (int i = 0; i < beatBins; i++) { profA[i] -= meanA; profB[i] -= meanB; }

        double normA = 0, normB = 0;
        for (int i = 0; i < beatBins; i++) { normA += profA[i] * profA[i]; normB += profB[i] * profB[i]; }
        double denom = Math.Sqrt(normA * normB);
        if (denom <= 1e-12) return (0, 0);

        int half = beatBins / 2;
        int bestLag = 0;
        double bestCorr = double.NegativeInfinity;
        for (int lag = -half; lag <= half; lag++)
        {
            double dot = 0;
            for (int i = 0; i < beatBins; i++)
            {
                int j = (i + lag + beatBins) % beatBins;
                dot += profA[i] * profB[j];
            }
            double corr = dot / denom;
            if (corr > bestCorr)
            {
                bestCorr = corr;
                bestLag = lag;
            }
        }

        double msPerBin = (beatSec * 1000.0) / beatBins;
        return (Math.Abs(bestLag) * msPerBin, bestCorr > 0 ? bestCorr : 0);
    }

    private static void Smooth3(double[] x)
    {
        if (x.Length < 3) return;
        double prev = x[0];
        for (int i = 1; i < x.Length - 1; i++)
        {
            double cur = x[i];
            x[i] = 0.25 * prev + 0.50 * cur + 0.25 * x[i + 1];
            prev = cur;
        }
    }

    private static double[] FoldModuloBeat(double[] env, int beatBins, double hopMs, double beatMs)
    {
        var acc = new double[beatBins];
        var cnt = new int[beatBins];
        for (int i = 0; i < env.Length; i++)
        {
            double phase = ((i * hopMs) % beatMs) / beatMs;
            int bin = Math.Clamp((int)(phase * beatBins), 0, beatBins - 1);
            acc[bin] += env[i];
            cnt[bin]++;
        }
        for (int b = 0; b < beatBins; b++)
            if (cnt[b] > 0) acc[b] /= cnt[b];
        return acc;
    }

    private static double[] OnsetEnvelope(float[] stereo, int startFrame, int bins, int hop, int sampleRate, bool lowPassOnly)
    {
        var lp = lowPassOnly ? BiQuadFilter.LowPassFilter(sampleRate, 150f, 0.707f) : null;
        var rms = new double[bins];
        for (int b = 0; b < bins; b++)
        {
            int f0 = startFrame + b * hop;
            double sum = 0;
            for (int k = 0; k < hop; k++)
            {
                int idx = (f0 + k) * 2;
                float mono = 0.5f * (stereo[idx] + stereo[idx + 1]);
                float sample = lp != null ? lp.Transform(mono) : mono;
                sum += sample * sample;
            }
            rms[b] = Math.Sqrt(sum / hop);
        }

        var onset = new double[bins];
        for (int b = 1; b < bins; b++)
            onset[b] = Math.Max(0, rms[b] - rms[b - 1]);
        return onset;
    }

    private static double Median(List<double> values)
    {
        var sorted = values.OrderBy(x => x).ToList();
        return sorted[sorted.Count / 2];
    }

    /// <summary>
    /// MX2 (#601) item 1: measures <see cref="AudioPlayerService.VariSpeedSampleProvider"/> at
    /// <paramref name="speed"/> (default 1.04, +4% DJ pitch fader) on pure sine tones from 1 kHz to 16 kHz.
    /// Reports exact high-frequency attenuation (dB) and worst in-band aliasing spur (dB below signal).
    /// </summary>
    /// <summary>Two click tracks at different tempos, mixed over 32 bars as the player does: the clicks must
    /// stay together, so a wrong playback speed or a cut-off overlap shows here before any library is scored.</summary>
    public static bool RunClickPairCheck()
    {
        bool allOk = true;
        foreach (var (outBpm, inBpm) in new[] { (172.0, 174.0), (174.0, 172.0), (174.0, 87.0) })
        {
            var files = new[] { WriteClicks(outBpm), WriteClicks(inBpm) };
            try
            {
                var decision = new PlaybackTransitionDecision(PlaybackTransitionPath.Planned,
                    SLSKDONET.Services.Timeline.TransitionPresetLibrary.Build("Blend", durationBarsOverride: 32), "Blend",
                    30 * 60.0 / outBpm, 0, inBpm, outBpm, null, null, null, null);
                var score = EvaluatePair(
                    new PlaylistTrackEntity { Title = $"{outBpm}", ResolvedFilePath = files[0] },
                    new PlaylistTrackEntity { Title = $"{inBpm}", ResolvedFilePath = files[1] }, decision, null, null);
                bool ok = score is { KickOffsetMs: <= 5, KickCorrelation: >= 0.9 };
                allOk &= ok;
                Console.WriteLine($"  click pair {outBpm:0} -> {inBpm:0} BPM: offset {score?.KickOffsetMs:0.0} ms, match {score?.KickCorrelation:0.00}  {(ok ? "ok" : "WRONG")}");
            }
            finally
            {
                foreach (var file in files) File.Delete(file);
            }
        }
        return allOk;
    }

    private static string WriteClicks(double bpm)
    {
        var path = Path.Combine(Path.GetTempPath(), $"mixbench-{Guid.NewGuid():N}.wav");
        using var writer = new WaveFileWriter(path, new WaveFormat(BusRate, 16, 1));
        double beat = 60.0 / bpm * BusRate;
        for (int i = 0; i < 90 * BusRate; i++)
        {
            double t = i % beat / BusRate; // a short 60 Hz kick on every beat
            writer.WriteSample((float)(0.8 * Math.Exp(-t * 30) * Math.Sin(2 * Math.PI * 60 * t)));
        }
        return path;
    }

    public static void RunVariSpeedMeasurement(double speed = 1.04)
    {
        const int sr = 44100;
        const int fftSize = 16384; // 2.69 Hz bin resolution
        double[] testFreqs = [1000, 4000, 8000, 10000, 12000, 14000, 16000];

        Console.WriteLine($"VariSpeedSampleProvider spectrum check @ speed={speed:0.00} (sr={sr} Hz, FFT={fftSize})");
        Console.WriteLine($"  {"Input Hz",10} {"Target Hz",10} {"Gain (dB)",10} {"Worst Alias (dBc)",18} {"SNR (dB)",10}");

        foreach (double fIn in testFreqs)
        {
            double fOut = fIn * speed;
            if (fOut >= sr * 0.49) continue;

            // Render enough samples for steady-state FFT (skip initial 1024 frames for filter warmup).
            int skip = 1024;
            int totalOut = skip + fftSize;
            int totalIn = (int)Math.Ceiling(totalOut * speed) + 256;
            var sine = new SineProvider(sr, fIn, totalIn);
            var vs = new AudioPlayerService.VariSpeedSampleProvider(sine) { Speed = speed };
            float[] rendered = RenderSamples(vs, totalOut);

            // Hann-windowed FFT over rendered[skip .. skip+fftSize]
            var fft = new Complex[fftSize];
            double winSum = 0;
            for (int i = 0; i < fftSize; i++)
            {
                double w = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * i / (fftSize - 1)));
                winSum += w;
                fft[i].X = (float)(rendered[skip + i] * w);
                fft[i].Y = 0;
            }
            int m = (int)Math.Log2(fftSize);
            FastFourierTransform.FFT(true, m, fft);

            int half = fftSize / 2;
            int targetBin = (int)Math.Round(fOut * fftSize / sr);
            double sigPower = 0;
            double noisePower = 0;
            double maxSpurPower = 0;

            for (int b = 1; b < half; b++)
            {
                double mag2 = (double)fft[b].X * fft[b].X + (double)fft[b].Y * fft[b].Y;
                if (Math.Abs(b - targetBin) <= 4)
                    sigPower += mag2;
                else
                {
                    noisePower += mag2;
                    if (mag2 > maxSpurPower) maxSpurPower = mag2;
                }
            }

            // Expected amplitude for unit sine with Hann window: (0.5 * winSum / fftSize)
            // NAudio FFT scales by 1/N in forward direction.
            double idealPeak = 0.5 * (winSum / fftSize);
            double idealPower = idealPeak * idealPeak * 1.5; // Hann main-lobe sum (~1.5x peak^2)
            // Compute exact RMS of rendered signal vs ideal unit sine (RMS = 1/sqrt(2)) for exact gain dB:
            double rmsSq = 0;
            for (int i = 0; i < fftSize; i++) rmsSq += (double)rendered[skip + i] * rendered[skip + i];
            double sigRms = Math.Sqrt(rmsSq / fftSize);
            double gainDb = 20.0 * Math.Log10(Math.Max(1e-12, sigRms / (1.0 / Math.Sqrt(2.0))));

            double worstAliasDbc = maxSpurPower > 1e-24 && sigPower > 1e-24
                ? 10.0 * Math.Log10(maxSpurPower / sigPower)
                : -140.0;
            double snrDb = noisePower > 1e-24 && sigPower > 1e-24
                ? 10.0 * Math.Log10(sigPower / noisePower)
                : 140.0;

            Console.WriteLine($"  {fIn,10:0} {fOut,10:0} {gainDb,10:+0.00;-0.00;0.00} {worstAliasDbc,18:0.0} {snrDb,10:0.0}");
        }
    }

    private sealed class SineProvider : ISampleProvider
    {
        private readonly int _sr;
        private readonly double _freq;
        private readonly int _total;
        private int _pos;

        public WaveFormat WaveFormat { get; }

        public SineProvider(int sampleRate, double freqHz, int totalFrames)
        {
            _sr = sampleRate;
            _freq = freqHz;
            _total = totalFrames;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int n = Math.Min(count, _total - _pos);
            double w = 2.0 * Math.PI * _freq / _sr;
            for (int i = 0; i < n; i++)
                buffer[offset + i] = (float)Math.Sin(w * (_pos + i));
            _pos += n;
            return n;
        }
    }
}
