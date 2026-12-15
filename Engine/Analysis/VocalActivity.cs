using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;

namespace SLSKDONET.Engine.Analysis;

/// <summary>Where a track sings, derived from the Demucs vocal stem's energy (#285).</summary>
public sealed record VocalActivityResult(
    float Density,
    float? StartSeconds,
    float? EndSeconds,
    VocalType Type,
    float Intensity,
    string CurveJson,
    IReadOnlyList<VocalSection>? Sections = null);

/// <summary>A stretch of singing, in seconds (#672).</summary>
public readonly record struct VocalSection(double Start, double End)
{
    public double Length => End - Start;
    public bool Overlaps(double start, double length) => Start < start + length && End > start;
}

/// <summary>
/// Turns a per-window RMS curve of an isolated vocal stem into the vocal fields analysis stores:
/// density, the vocal span, the <see cref="VocalType"/> class, the intensity and the per-window
/// activity curve.
///
/// A window is "voiced" when its RMS is within <see cref="DefaultThresholdDb"/> of the stem's peak
/// and above <see cref="AbsoluteFloor"/> (so a track whose vocal stem is nothing but leakage or
/// silence — an instrumental — never reads as voiced). The span is the first and last window that
/// sit inside a run of at least <see cref="MinRunWindows"/> consecutive voiced windows, so a single
/// stray hit doesn't stretch it across the whole track.
/// </summary>
public static class VocalActivity
{
    /// <summary>Density below this reads as instrumental (matches the existing <see cref="VocalType"/> docs).</summary>
    public const float InstrumentalDensity = 0.05f;

    /// <summary>Density at or above this reads as a lead vocal; in between is sparse vocal chops.</summary>
    public const float LeadVocalDensity = 0.35f;

    /// <summary>A voiced window's RMS may be this many dB below the stem's peak.</summary>
    public const float DefaultThresholdDb = -28f;

    /// <summary>Absolute RMS floor: below this the stem is treated as silent/leakage regardless of its peak.</summary>
    public const float AbsoluteFloor = 1e-3f;

    /// <summary>Consecutive voiced windows needed to open or close the span.</summary>
    public const int MinRunWindows = 2;

    public static VocalActivityResult FromStemRms(
        IReadOnlyList<float> rms,
        double windowSeconds,
        float thresholdDb = DefaultThresholdDb)
    {
        if (rms is null || rms.Count == 0)
            return new VocalActivityResult(0, null, null, VocalType.Instrumental, 0, "[]");

        var peak = rms.Max();
        if (peak <= 0f || !float.IsFinite(peak) || peak < AbsoluteFloor)
            return new VocalActivityResult(0, null, null, VocalType.Instrumental, 0, Curve(rms, peak));

        var threshold = Math.Max(peak * DbToLinear(thresholdDb), AbsoluteFloor);
        var voiced = new bool[rms.Count];
        for (var i = 0; i < rms.Count; i++)
            voiced[i] = rms[i] >= threshold;

        var density = voiced.Count(v => v) / (float)voiced.Length;

        int? first = null, last = null;
        for (var i = 0; i + MinRunWindows - 1 < voiced.Length; i++)
        {
            if (!RunVoiced(voiced, i, MinRunWindows)) continue;
            first ??= i;
            last = i + MinRunWindows - 1;
        }

        var type = density < InstrumentalDensity ? VocalType.Instrumental
            : density < LeadVocalDensity ? VocalType.VocalChops
            : VocalType.LeadVocal;

        float intensity = 0f;
        var voicedSum = 0f;
        var voicedCount = 0;
        for (var i = 0; i < rms.Count; i++)
        {
            if (!voiced[i]) continue;
            voicedSum += Math.Min(1f, rms[i] / peak);
            voicedCount++;
        }
        if (voicedCount > 0)
            intensity = voicedSum / voicedCount;

        return new VocalActivityResult(
            density,
            first is int f ? (float)(f * windowSeconds) : null,
            last is int l ? (float)((l + 1) * windowSeconds) : null,
            type,
            intensity,
            Curve(rms, peak));
    }

    /// <summary>Writes the result onto the analysis row.</summary>
    public static void Apply(VocalActivityResult result, AudioFeaturesEntity features)
    {
        features.VocalDensity = result.Density;
        features.VocalStartSeconds = result.StartSeconds;
        features.VocalEndSeconds = result.EndSeconds;
        features.DetectedVocalType = result.Type;
        features.VocalIntensity = result.Intensity;
        features.VocalDensityCurveJson = result.CurveJson;
        if (result.Sections != null)
        {
            features.VocalSectionsJson = SectionsJson(result.Sections);
            features.VocalQuickScanned = true;
            double dur = features.TrackDuration > 0 ? features.TrackDuration : (result.EndSeconds ?? 0);
            features.VocalsOnlyInIntro = result.Type != VocalType.Instrumental
                && result.Sections.Count > 0
                && dur > 0
                && result.Sections.All(s => s.End <= dur * IntroOnlyCutoffFraction);
        }
    }

    /// <summary>
    /// True when a row has been measured with the stem-vs-mix rule (#672). A curve alone doesn't count: 65 tracks on
    /// the owner's library carried a curve from an older, pre-stem method, and they must be measured again.
    /// </summary>
    public static bool IsMeasured(AudioFeaturesEntity features) => features.VocalSectionsJson != null;

    // ── #672: sections from the vocal stem compared with the mix ─────────────────────────────

    /// <summary>Analysis frame for the stem-vs-mix rule.</summary>
    public const double FrameSeconds = 0.1;

    /// <summary>A frame sings when the vocal stem is within this many dB of the whole mix in that frame…</summary>
    public const double ShareOfMixDb = -10;

    /// <summary>…and louder than this (absolute, dBFS): quiet frames and bleed don't count.</summary>
    public const double VocalFloorDb = -45;

    /// <summary>Gaps shorter than this inside the singing are closed (a breath, a short pause).</summary>
    public const double MergeGapSeconds = 1.5;

    /// <summary>Sections shorter than this are dropped (a stray syllable, a hit that leaked into the stem).</summary>
    public const double MinSectionSeconds = 1.0;

    /// <summary>
    /// Where a track sings, from the energy of its separated vocal stem compared with the mix, per
    /// <see cref="FrameSeconds"/> frame (both in dB, <see cref="FrameDb"/>). Measured on 21 library tracks against
    /// timed lyrics (StemBenchmark, 2026-11-29): the same F1 as the stem-only rules (0.92–0.93) and the least
    /// singing marked on instrumentals, because on an instrumental the "vocal" stem is bleed far below the mix.
    /// </summary>
    public static VocalActivityResult FromStemAndMix(IReadOnlyList<double> vocalDb, IReadOnlyList<double> mixDb)
    {
        int n = Math.Min(vocalDb.Count, mixDb.Count);
        if (n == 0)
            return new VocalActivityResult(0, null, null, VocalType.Instrumental, 0, "[]", Array.Empty<VocalSection>());

        var voiced = new bool[n];
        for (int f = 0; f < n; f++)
            voiced[f] = vocalDb[f] - mixDb[f] >= ShareOfMixDb && vocalDb[f] >= VocalFloorDb;

        var sections = Sections(voiced, FrameSeconds);
        double sung = sections.Sum(s => s.Length);
        double duration = n * FrameSeconds;
        float density = (float)Math.Clamp(sung / duration, 0, 1);

        var type = density < InstrumentalDensity ? VocalType.Instrumental
            : density < LeadVocalDensity ? VocalType.VocalChops
            : VocalType.LeadVocal;

        // Intensity: how loud the singing is relative to the stem's loudest frame, over the sung frames.
        double peak = double.NegativeInfinity;
        for (int f = 0; f < n; f++) peak = Math.Max(peak, vocalDb[f]);
        double sum = 0;
        int count = 0;
        foreach (var s in sections)
            for (int f = (int)Math.Round(s.Start / FrameSeconds); f < Math.Min(n, (int)Math.Round(s.End / FrameSeconds)); f++)
            {
                sum += Math.Pow(10, (vocalDb[f] - peak) / 20);
                count++;
            }

        return new VocalActivityResult(
            density,
            sections.Count > 0 ? (float)sections[0].Start : null,
            sections.Count > 0 ? (float)sections[^1].End : null,
            type,
            count > 0 ? (float)(sum / count) : 0f,
            DownsampledCurve(vocalDb, n, peak),
            sections);
    }

    /// <summary>Voiced frames → sections: gaps under <see cref="MergeGapSeconds"/> closed, runs under <see cref="MinSectionSeconds"/> dropped.</summary>
    public static List<VocalSection> Sections(IReadOnlyList<bool> voiced, double frameSeconds)
    {
        var runs = new List<(int Start, int End)>();
        for (int i = 0; i < voiced.Count;)
        {
            if (!voiced[i]) { i++; continue; }
            int j = i;
            while (j < voiced.Count && voiced[j]) j++;
            runs.Add((i, j));
            i = j;
        }

        int mergeFrames = (int)Math.Round(MergeGapSeconds / frameSeconds);
        var merged = new List<(int Start, int End)>();
        foreach (var run in runs)
        {
            if (merged.Count > 0 && run.Start - merged[^1].End < mergeFrames)
                merged[^1] = (merged[^1].Start, run.End);
            else
                merged.Add(run);
        }

        int minFrames = (int)Math.Round(MinSectionSeconds / frameSeconds);
        return merged
            .Where(r => r.End - r.Start >= minFrames)
            .Select(r => new VocalSection(Math.Round(r.Start * frameSeconds, 1), Math.Round(r.End * frameSeconds, 1)))
            .ToList();
    }

    /// <summary>Energy per frame in dB (10·log10 of the mean square), interleaved PCM averaged to mono.</summary>
    public static double[] FrameDb(float[] interleaved, int channels, int sampleRate, double frameSeconds = FrameSeconds, CancellationToken ct = default)
    {
        if (interleaved.Length == 0 || channels <= 0 || sampleRate <= 0) return Array.Empty<double>();
        int frameLen = Math.Max(1, (int)Math.Round(sampleRate * frameSeconds));
        int frames = interleaved.Length / channels / frameLen;
        var db = new double[frames];
        for (int f = 0; f < frames; f++)
        {
            ct.ThrowIfCancellationRequested();
            double sum = 0;
            for (int i = f * frameLen; i < (f + 1) * frameLen; i++)
            {
                float sample = 0f;
                for (int c = 0; c < channels; c++) sample += interleaved[i * channels + c];
                sample /= channels;
                sum += (double)sample * sample;
            }
            db[f] = 10 * Math.Log10(sum / frameLen + 1e-12);
        }
        return db;
    }

    public static string SectionsJson(IEnumerable<VocalSection> sections) =>
        "[" + string.Join(",", sections.Select(s => string.Create(CultureInfo.InvariantCulture, $"[{s.Start:0.0},{s.End:0.0}]"))) + "]";

    /// <summary>Singing with less than this many bars of rest in between is one vocal part.</summary>
    public const int PartGapBars = 4;

    /// <summary>
    /// The vocal parts a DJ thinks in (a verse, a chorus): sections with a rest shorter than
    /// <see cref="PartGapBars"/> bars are one part. Without a tempo, 120 BPM is assumed.
    /// </summary>
    public static IReadOnlyList<VocalSection> Parts(IReadOnlyList<VocalSection> sections, double bpm)
    {
        double gap = PartGapBars * 240 / (bpm > 0 ? bpm : 120);
        var parts = new List<VocalSection>();
        foreach (var s in sections.OrderBy(s => s.Start))
        {
            if (parts.Count > 0 && s.Start - parts[^1].End < gap)
                parts[^1] = new VocalSection(parts[^1].Start, Math.Max(parts[^1].End, s.End));
            else
                parts.Add(s);
        }
        return parts;
    }

    /// <summary>Stored sections; null when the track hasn't been measured with the section rule (or the JSON is damaged).</summary>
    public static IReadOnlyList<VocalSection>? ParseSections(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            return doc.RootElement.EnumerateArray()
                .Select(e => new VocalSection(e[0].GetDouble(), e[1].GetDouble()))
                .ToList();
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or IndexOutOfRangeException)
        {
            Serilog.Log.Warning(ex, "[VocalActivity] Unreadable vocal sections {Json}", json.Length > 80 ? json[..80] : json);
            return null;
        }
    }

    /// <summary>The vocal level per 0.5 s (max of its frames) relative to the loudest frame, 0..1, for the waveform curve.</summary>
    private static string DownsampledCurve(IReadOnlyList<double> vocalDb, int n, double peak)
    {
        int per = (int)Math.Round(0.5 / FrameSeconds);
        var parts = new List<string>();
        for (int f = 0; f < n; f += per)
        {
            double max = double.NegativeInfinity;
            for (int k = f; k < Math.Min(n, f + per); k++) max = Math.Max(max, vocalDb[k]);
            double level = Math.Clamp(Math.Pow(10, (max - peak) / 20), 0, 1);
            parts.Add(level.ToString("0.##", CultureInfo.InvariantCulture));
        }
        return "[" + string.Join(",", parts) + "]";
    }

    /// <summary>RMS per window over interleaved float PCM, averaged to mono. The final partial window is kept (#303).</summary>
    public static float[] ComputeWindowRms(float[] interleaved, int channels, int sampleRate, double windowSeconds, CancellationToken ct = default)
    {
        if (interleaved.Length == 0 || channels <= 0 || sampleRate <= 0 || windowSeconds <= 0)
            return Array.Empty<float>();

        var windowFrames = Math.Max(1, (int)Math.Round(sampleRate * windowSeconds));
        var frames = interleaved.Length / channels;
        var windowCount = (int)Math.Ceiling(frames / (double)windowFrames);
        var rms = new float[windowCount];

        for (var w = 0; w < windowCount; w++)
        {
            ct.ThrowIfCancellationRequested();
            var startFrame = w * windowFrames;
            var endFrame = Math.Min(frames, startFrame + windowFrames);
            double sumSquares = 0.0;
            for (var f = startFrame; f < endFrame; f++)
            {
                float sample = 0f;
                for (var c = 0; c < channels; c++)
                    sample += interleaved[f * channels + c];
                sample /= channels;
                sumSquares += (double)sample * sample;
            }
            var count = endFrame - startFrame;
            rms[w] = count > 0 ? (float)Math.Sqrt(sumSquares / count) : 0f;
        }

        return rms;
    }

    private static string Curve(IReadOnlyList<float> rms, float peak)
    {
        var parts = new string[rms.Count];
        for (var i = 0; i < rms.Count; i++)
        {
            var normalized = peak > 0f ? Math.Min(1f, rms[i] / peak) : 0f;
            parts[i] = normalized.ToString("0.##", CultureInfo.InvariantCulture);
        }
        return "[" + string.Join(",", parts) + "]";
    }

    private static bool RunVoiced(bool[] voiced, int start, int length)
    {
        for (var i = start; i < start + length; i++)
            if (!voiced[i]) return false;
        return true;
    }

    // ── #674 V3: Library quick vocal scan (strided chunks) ──────────────────────────────────

    /// <summary>Default chunk stride for quick scan: separate every 3rd 7.8 s chunk (~1/3–1/4 cost).</summary>
    public const int QuickScanChunkStride = 3;

    /// <summary>
    /// Initial uncalibrated quick-scan threshold: share &lt; this → Instrumental, ≥ this → VocalChops ("Some vocals").
    /// Pending calibration against ~50 owner-labelled tracks (#674).
    /// </summary>
    public const float QuickScanSomeVocalsThreshold = 0.05f;

    /// <summary>
    /// Initial uncalibrated quick-scan threshold: share ≥ this → LeadVocal ("Vocal").
    /// Pending calibration against ~50 owner-labelled tracks (#674).
    /// </summary>
    public const float QuickScanVocalThreshold = 0.30f;

    /// <summary>Tracks whose voiced frames all lie within the first 35% of duration are flagged as intro-only vocals.</summary>
    public const double IntroOnlyCutoffFraction = 0.35;

    public sealed record QuickVocalScanResult(
        float VocalShare,
        VocalType Class,
        bool VocalsOnlyInIntro,
        int ChunksSampled,
        int TotalChunks);

    /// <summary>
    /// Estimates vocal share, class (<see cref="VocalType.Instrumental"/> / <see cref="VocalType.VocalChops"/> /
    /// <see cref="VocalType.LeadVocal"/>), and intro-only status from strided separated chunks (#674).
    /// Uses the same stem-vs-mix frame rule (<see cref="ShareOfMixDb"/>, <see cref="VocalFloorDb"/>) as full measurement.
    /// </summary>
    public static QuickVocalScanResult FromStridedChunks(
        IReadOnlyList<(double StartSeconds, IReadOnlyList<double> VocalDb, IReadOnlyList<double> MixDb)> chunks,
        double trackDurationSeconds,
        int totalChunks,
        float someVocalsThreshold = QuickScanSomeVocalsThreshold,
        float vocalThreshold = QuickScanVocalThreshold)
    {
        if (chunks is null || chunks.Count == 0)
            return new QuickVocalScanResult(0f, VocalType.Instrumental, false, 0, totalChunks);

        int totalFrames = 0;
        int voicedFrames = 0;
        double lastVoicedSecond = 0;

        foreach (var (startSec, vocalDb, mixDb) in chunks)
        {
            int n = Math.Min(vocalDb.Count, mixDb.Count);
            if (n == 0) continue;

            var voiced = new bool[n];
            for (int f = 0; f < n; f++)
                voiced[f] = vocalDb[f] - mixDb[f] >= ShareOfMixDb && vocalDb[f] >= VocalFloorDb;

            // Reuse the section filter inside each chunk so stray single-frame bleed doesn't count.
            var sections = Sections(voiced, FrameSeconds);
            foreach (var sec in sections)
            {
                int secFrames = Math.Max(1, (int)Math.Round(sec.Length / FrameSeconds));
                voicedFrames += secFrames;
                double endSec = startSec + sec.End;
                if (endSec > lastVoicedSecond) lastVoicedSecond = endSec;
            }
            totalFrames += n;
        }

        float share = totalFrames > 0 ? Math.Clamp(voicedFrames / (float)totalFrames, 0f, 1f) : 0f;
        var vocalClass = ClassifyQuickScan(share, someVocalsThreshold, vocalThreshold);
        bool introOnly = vocalClass != VocalType.Instrumental
            && trackDurationSeconds > 0
            && lastVoicedSecond > 0
            && lastVoicedSecond <= trackDurationSeconds * IntroOnlyCutoffFraction;

        return new QuickVocalScanResult(share, vocalClass, introOnly, chunks.Count, totalChunks);
    }

    /// <summary>Classifies a quick-scan vocal share into Instrumental / Some vocals (VocalChops) / Vocal (LeadVocal).</summary>
    public static VocalType ClassifyQuickScan(
        float vocalShare,
        float someVocalsThreshold = QuickScanSomeVocalsThreshold,
        float vocalThreshold = QuickScanVocalThreshold) =>
        vocalShare < someVocalsThreshold ? VocalType.Instrumental
        : vocalShare < vocalThreshold ? VocalType.VocalChops
        : VocalType.LeadVocal;

    /// <summary>Applies quick-scan fields onto <paramref name="features"/> without overwriting full-pass sections.</summary>
    public static void ApplyQuickScan(QuickVocalScanResult result, AudioFeaturesEntity features)
    {
        features.VocalDensity = result.VocalShare;
        features.DetectedVocalType = result.Class;
        features.VocalsOnlyInIntro = result.VocalsOnlyInIntro;
        features.VocalQuickScanned = true;
    }

    private static float DbToLinear(float db) => (float)Math.Pow(10.0, db / 20.0);
}
