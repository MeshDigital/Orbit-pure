using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SLSKDONET.Data.Entities;
using SLSKDONET.Services.Rekordbox;

namespace SLSKDONET.Services.AudioAnalysis;

/// <summary>
/// Fits a constant tempo + phase to a beat tracker's tick positions, replacing two lossy
/// shortcuts that left ORBIT's grid uncorrelated with a DJ's hand-placed cues (measured with
/// Tests/CueBenchmark: 52% of Rekordbox cues on an ORBIT beat — chance level):
///
///   1. BPM came from an integer histogram bin (and for DnB, an integer half-time reading doubled),
///      so a real 174.00 track was stored as 173 or 178 — at 178 the grid slips a full beat every
///      ~11 bars.
///   2. Essentia's ticks are quantised to whole analysis frames (512 samples at 44.1 kHz = 11.6 ms),
///      so individual intervals only take a few discrete values (e.g. 172.27 / 178.2 BPM around DnB
///      tempo). Their median is one of those values; their least-squares slope over the whole track
///      is not.
///
/// The fit first finds the period most ticks agree on (a consensus search, robust to stretches where
/// the tracker wandered or dropped out), then refines time = a + b·index by least squares over only
/// the agreeing ticks. Pure, so it runs both in the analysis pipeline and as an in-place recompute
/// over already-analysed tracks' stored ticks (<see cref="BeatGridRecomputeService"/>).
/// </summary>
public static class BeatGridFitter
{
    public sealed record Fit(double PeriodSeconds, double PhaseSeconds, double Bpm, int TicksUsed, double ResidualRmsBeats);

    private const int MinTicks = 16;
    private const double MaxResidualRmsBeats = 0.12; // above this the track has no single steady tempo
    private const double MinInlierFraction = 0.4;    // below this, too few ticks agree on one grid

    /// <summary>
    /// Fits the ticks and returns the grid at the octave closest to <paramref name="bpmHint"/>
    /// (the already-decided, octave-corrected BPM — ticks are often at half-time for DnB). Returns
    /// null when there are too few ticks or no steady tempo, in which case callers keep what they had.
    /// </summary>
    public static Fit? FitTicks(IReadOnlyList<double> ticks, double bpmHint)
    {
        if (ticks.Count < MinTicks) return null;

        var intervals = new List<double>(ticks.Count - 1);
        for (int i = 1; i < ticks.Count; i++)
        {
            double iv = ticks[i] - ticks[i - 1];
            if (iv > 0.15 && iv < 3.0) intervals.Add(iv);
        }
        if (intervals.Count < MinTicks - 1) return null;

        intervals.Sort();
        double median = intervals[intervals.Count / 2];
        // The median is itself one of the frame-quantised values (can be ~2% off); the mean of the
        // single-beat intervals around it averages the quantisation out — a good centre for the
        // consensus search below.
        var singleBeat = intervals.Where(iv => Math.Abs(iv / median - 1.0) < 0.15).ToList();
        double period = singleBeat.Count > 0 ? singleBeat.Average() : median;

        // Consensus search: the tempo that the MOST ticks agree with, not the average of all of them.
        // A beat tracker often wanders for a stretch (a breakdown, a half-time section) and a plain
        // least-squares fit over every tick gets dragged 1-4 BPM off by it; the steady sections all
        // line up on one period, which this finds. Least squares then only refines it, over the
        // ticks that agree (measured with Tests/CueBenchmark --refit).
        var (b, a) = ConsensusPeriod(ticks, period); // b = period, a = phase (time of beat 0)

        var used = new bool[ticks.Count];
        var index = new long[ticks.Count];
        int usedCount = 0;
        double rms = 0;
        for (int pass = 0; pass < 3; pass++)
        {
            // Global indexing against the current line: no error can accumulate from one bad gap.
            usedCount = 0;
            for (int i = 0; i < ticks.Count; i++)
            {
                double pos = (ticks[i] - a) / b;
                index[i] = (long)Math.Round(pos);
                used[i] = Math.Abs(pos - index[i]) <= 0.1;
                if (used[i]) usedCount++;
            }
            if (usedCount < MinTicks) return null;
            (a, b) = LeastSquares(ticks, index, used);
            if (b <= 0) return null;
        }

        double sumSq = 0;
        usedCount = 0;
        for (int i = 0; i < ticks.Count; i++)
        {
            double resid = (ticks[i] - (a + b * index[i])) / b;
            if (Math.Abs(resid) > 0.1) continue;
            usedCount++;
            sumSq += resid * resid;
        }
        rms = usedCount > 0 ? Math.Sqrt(sumSq / usedCount) : double.MaxValue;
        // No single steady tempo: too few ticks agree on one grid.
        if (usedCount < Math.Max(MinTicks, ticks.Count * MinInlierFraction) || rms > MaxResidualRmsBeats) return null;

        // Octave: the tick rate is the beat tracker's pulse, not necessarily the musical beat.
        double tickBpm = 60.0 / b;
        double multiplier = 1.0;
        if (bpmHint > 0)
        {
            double best = double.MaxValue;
            foreach (var m in new[] { 0.5, 1.0, 2.0, 4.0 })
            {
                double err = Math.Abs(Math.Log(tickBpm * m / bpmHint));
                if (err < best) { best = err; multiplier = m; }
            }
        }
        double beatPeriod = b / multiplier;

        // Phase: the earliest grid beat at or after time zero — extrapolated back from the first tick
        // rather than starting at it. Measured (Tests/CueBenchmark): a DJ's Rekordbox phrase markers
        // line up with 8-bar lines counted from this beat 45% of the time, versus 12% when the grid
        // starts at the beat tracker's first tick (which often comes a few beats into the track).
        // Rekordbox's own beat 1 — which PSSI phrase indices count from — sits here too.
        double phase = a - Math.Floor(a / beatPeriod) * beatPeriod;
        return new Fit(beatPeriod, phase, 60.0 / beatPeriod, usedCount, rms);
    }

    /// <summary>
    /// Replaces <see cref="AudioFeaturesEntity.Bpm"/>, <see cref="AudioFeaturesEntity.BeatGridJson"/>
    /// and <see cref="AudioFeaturesEntity.DownbeatOffsetSeconds"/> with the fitted grid. The downbeat
    /// keeps whatever bar-phase decision was already made — it is moved to the nearest fitted beat,
    /// not re-chosen. Returns false (entity untouched) when the ticks can't be fitted.
    /// </summary>
    public static bool ApplyTo(AudioFeaturesEntity features, IReadOnlyList<double> ticks, StructuralEvents? structuralEvents = null)
    {
        var fit = FitTicks(ticks, features.Bpm);
        if (fit is null) return false;

        return Write(features, fit, ticks, structuralEvents);
    }

    /// <summary>
    /// Moves a fitted grid half a beat: the tempo stays, the beats go where the off-beats were. The bar is
    /// chosen again from the structure, or else stays at the nearest beat. False (untouched) when the stored grid
    /// can't be fitted or belongs to the user or Rekordbox.
    /// </summary>
    public static bool MoveHalfABeat(AudioFeaturesEntity features)
    {
        var beats = ParseTicks(features.BeatGridJson);
        if (GridWriteRules.Decide(features.GridSource, features.GridVerified, GridWriteRules.SourceAnalysis) != GridWriteRules.Decision.Apply
            || FitTicks(beats, features.Bpm) is not { } fit) return false;
        double half = fit.PeriodSeconds / 2;
        return Write(features, fit with { PhaseSeconds = fit.PhaseSeconds >= half ? fit.PhaseSeconds - half : fit.PhaseSeconds + half },
            beats, StructuralEventsFrom(features));
    }

    /// <summary>
    /// Moves ORBIT's own grid onto the hits: every beat by <paramref name="offset"/>, plus <paramref name="perBeat"/>
    /// for each beat before it when the tempo was slightly off. The bar stays on the same beat and the confidence, which
    /// is about the tempo fit and the bar, stays as it was. False (untouched) when the grid isn't ORBIT's.
    /// </summary>
    public static bool MoveOntoHits(AudioFeaturesEntity features, double offset, double perBeat)
    {
        var beats = ParseTicks(features.BeatGridJson);
        if (beats.Length < 2 || GridWriteRules.Decide(features.GridSource, features.GridVerified, GridWriteRules.SourceAnalysis) != GridWriteRules.Decision.Apply)
            return false;
        double period = (beats[^1] - beats[0]) / (beats.Length - 1) + perBeat;
        int bar = 0;
        for (int i = 1; i < beats.Length; i++)
            if (Math.Abs(beats[i] - features.DownbeatOffsetSeconds) < Math.Abs(beats[bar] - features.DownbeatOffsetSeconds)) bar = i;
        var moved = new List<double>(beats.Length);
        for (int i = 0; i < beats.Length; i++)
        {
            double t = Math.Round(beats[i] + offset + perBeat * i, 4);
            if (t >= 0) moved.Add(t);
            else bar = Math.Max(bar - 1, bar == 0 ? 3 : 0); // the first beat fell off the start: its bar begins at beat 5
        }
        // ORBIT's grids may tick at half or double the BPM: only the change in spacing counts.
        double bpm = features.Bpm * (period - perBeat) / period;
        return GridWriteRules.TryApplyAnalysisGrid(features, bpm, moved, moved[Math.Min(bar, moved.Count - 1)], features.GridConfidence ?? 0.75f);
    }

    private static bool Write(AudioFeaturesEntity features, Fit fit, IReadOnlyList<double> ticks, StructuralEvents? structuralEvents)
    {
        double duration = features.TrackDuration > 0 ? features.TrackDuration : ticks[^1] + fit.PeriodSeconds;
        int count = Math.Max(1, (int)Math.Floor((duration - fit.PhaseSeconds) / fit.PeriodSeconds) + 1);
        var grid = new double[count];
        for (int k = 0; k < count; k++) grid[k] = Math.Round(fit.PhaseSeconds + k * fit.PeriodSeconds, 4);

        // Downbeat: structural events decide the bar phase when they can; otherwise keep the bar
        // phase already chosen (moved onto the nearest fitted beat).
        int anchorIndex;
        var barPhase = structuralEvents is null ? null : EstimateBarPhase(fit, structuralEvents);
        if (barPhase is int phase)
        {
            anchorIndex = Math.Min(phase, count - 1);
        }
        else
        {
            double oldAnchor = features.DownbeatOffsetSeconds > 0 ? features.DownbeatOffsetSeconds : ticks[0];
            anchorIndex = (int)Math.Clamp(Math.Round((oldAnchor - fit.PhaseSeconds) / fit.PeriodSeconds), 0, count - 1);
        }

        double downbeat = grid[anchorIndex];
        double? barAgreement = structuralEvents is null ? null : BarPhaseAgreement(fit.PeriodSeconds, downbeat, structuralEvents);
        float confidence = GridWriteRules.ComputeConfidence(fit, ticks.Count, barAgreement);
        return GridWriteRules.TryApplyAnalysisGrid(features, fit.Bpm, grid, downbeat, confidence);
    }

    /// <summary>
    /// Adopts Rekordbox's own analysed beat grid (PQTZ) when it demonstrably belongs to this audio.
    /// Rekordbox's grid is what a Rekordbox user's quantised cues snap to, and it carries real
    /// downbeats, which ORBIT otherwise has to estimate (bar phase right only ~55% of the time).
    ///
    /// Guard against a wrong match (lookup can fall back to filename only, and two copies of a
    /// track can differ in lead-in): at least half of ORBIT's own beat-tracker ticks must land within
    /// 70 ms of a Rekordbox beat. Half-time ticks still pass (they coincide with every other beat).
    /// Returns false, leaving the entity untouched, when the grid is missing, too short, doesn't
    /// line up, or the current grid is user-owned (kept as a suggestion instead).
    /// </summary>
    public static bool ApplyRekordboxGrid(AudioFeaturesEntity features, IReadOnlyList<RekordboxBeat> beats, IReadOnlyList<double> orbitTicks)
    {
        if (beats.Count < 64) return false;
        var times = beats.Select(b => b.TimeSeconds).ToArray();
        if (features.TrackDuration > 0 && times[^1] > features.TrackDuration + 2) return false; // a longer file

        if (orbitTicks.Count >= MinTicks)
        {
            int agree = 0;
            foreach (var t in orbitTicks)
            {
                int i = Array.BinarySearch(times, t);
                if (i < 0) i = ~i;
                double nearest = double.MaxValue;
                if (i < times.Length) nearest = Math.Abs(times[i] - t);
                if (i > 0) nearest = Math.Min(nearest, Math.Abs(times[i - 1] - t));
                if (nearest <= 0.07) agree++;
            }
            if (agree < orbitTicks.Count * 0.5) return false; // half a beat apart is settled by HalfBeatGridCorrector
        }
        return WriteRekordboxGrid(features, beats, times);
    }

    /// <summary>Stores Rekordbox's grid as the track's own, if the write rules allow it.</summary>
    internal static bool WriteRekordboxGrid(AudioFeaturesEntity features, IReadOnlyList<RekordboxBeat> beats, double[] times)
    {
        var bpms = beats.Select(b => b.Bpm).Where(b => b > 0).OrderBy(b => b).ToList();
        if (bpms.Count == 0) return false;
        int firstDownbeat = beats.ToList().FindIndex(b => b.BeatInBar == 1);

        double bpm = bpms[bpms.Count / 2];
        double downbeat = times[Math.Max(0, firstDownbeat)];
        return GridWriteRules.TryApplyRekordboxGrid(features, bpm, times, downbeat);
    }

    /// <summary>
    /// How far <paramref name="beats"/> sit from the nearest of <paramref name="reference"/>, as the median in
    /// beats of the reference (-0.5..0.5; ±0.5 = exactly between two beats). NaN when either is too short.
    /// </summary>
    public static double MedianOffsetBeats(IReadOnlyList<double> beats, IReadOnlyList<double> reference)
    {
        if (beats.Count == 0 || reference.Count < 2) return double.NaN;
        var offsets = new List<double>(beats.Count);
        int i = 0;
        foreach (var t in beats)
        {
            if (t < reference[0] || t > reference[^1]) continue;
            while (i + 2 < reference.Count && reference[i + 1] <= t) i++;
            double period = reference[i + 1] - reference[i];
            if (period <= 0) continue;
            double phase = (t - reference[i]) / period;
            offsets.Add(phase > 0.5 ? phase - 1 : phase);
        }
        if (offsets.Count == 0) return double.NaN;
        // A set around half a beat is spread over both signs; fold it to one side before taking the median.
        if (offsets.Average(Math.Abs) > 0.25) for (int k = 0; k < offsets.Count; k++) offsets[k] = Math.Abs(offsets[k]);
        offsets.Sort();
        return offsets[offsets.Count / 2];
    }

    /// <summary>One piecewise-constant tempo section of a variable-tempo grid (issue #226).</summary>
    public sealed record TempoSection(int StartBeatIndex, double StartSeconds, double Bpm);

    /// <summary>
    /// The BPM of the tempo section containing <paramref name="timeSeconds"/> (issue #226). For a
    /// steady track this is the fallback BPM. Consumers use this at a mix-in / mix-out point.
    /// </summary>
    public static double LocalBpmAt(IReadOnlyList<double> ticks, double timeSeconds, double fallbackBpm)
    {
        // A clean piecewise grid (user-edited or Rekordbox) is read literally; raw beat-tracker ticks
        // produce many tiny "exact" runs and go through the noise-tolerant fitter instead.
        var exact = ExactSections(ticks);
        var sections = exact.Count is >= 2 and <= 8 ? exact : FitSections(ticks);
        if (sections.Count <= 1) return fallbackBpm;
        for (int i = 0; i < sections.Count; i++)
        {
            double end = i + 1 < sections.Count ? sections[i + 1].StartSeconds : double.MaxValue;
            if (timeSeconds < end) return sections[i].Bpm;
        }
        return sections[^1].Bpm;
    }

    /// <summary>
    /// Fits a variable-tempo beat list as piecewise-constant sections. Change-point detection on the
    /// rolling-<b>mean</b> beat interval finds where the tempo genuinely shifts (minimum
    /// <paramref name="minSectionBeats"/> beats; sections within <paramref name="changeThresholdRatio"/>
    /// merged), then each section's BPM is its average beat spacing (first to last beat) — the beat
    /// list stays the single source of truth, and the sections are derived, not stored. A steady
    /// track yields one section.
    /// <para>
    /// Why a mean and a 3% threshold: Essentia's raw ticks are quantised to 512-sample frames, so a
    /// steady 174 BPM track's intervals alternate between ~172.27 and ~178.2 BPM (see the class doc).
    /// A rolling median of those picks one of the two quantised values and a 0.3% threshold split on
    /// the alternation — 95 of 5,901 real tracks (all steady DnB) were flagged variable-tempo
    /// (2026-11-11). The mean averages the quantisation out; real tempo changes (transition edits,
    /// 108 → 128) are far above 3%.
    /// </para>
    /// </summary>
    public static IReadOnlyList<TempoSection> FitSections(
        IReadOnlyList<double> ticks,
        int minSectionBeats = 32,
        double changeThresholdRatio = 0.03)
    {
        if (ticks.Count < 2) return Array.Empty<TempoSection>();
        int n = ticks.Count;

        var interval = new double[n - 1];
        for (int i = 0; i < n - 1; i++) interval[i] = ticks[i + 1] - ticks[i];

        // Octave folding: beat trackers drop to half-time in breakdowns, miss beats (a 2× gap) or add
        // off-beat ticks (a ½× gap). None of that is a tempo change — a real one never halves or
        // doubles — so fold each interval onto the track's dominant beat period first. Without this,
        // 94 of 5,901 real tracks (half-time DnB breakdowns: 86 ↔ 175 BPM) still read as variable.
        var sortedIntervals = (double[])interval.Clone();
        Array.Sort(sortedIntervals);
        double dominant = sortedIntervals[sortedIntervals.Length / 2];
        if (dominant > 0)
        {
            for (int i = 0; i < interval.Length; i++)
            {
                double v = interval[i];
                if (v > dominant * 1.5) v /= Math.Round(v / dominant);           // 2 or 3 beats in one gap
                else if (v > 0 && v < dominant * 0.75) v *= Math.Round(dominant / v); // 2 or 3 ticks per beat
                interval[i] = v;
            }
        }

        // Two-sided window test: the mean interval of the W beats before idx vs the W beats after it.
        // Comparing neighbouring rolling means would only see 1/W of a step change per beat.
        const int W = 16;
        var prefix = new double[interval.Length + 1];
        for (int i = 0; i < interval.Length; i++) prefix[i + 1] = prefix[i] + interval[i];
        double MeanOf(int lo, int hi) => (prefix[hi] - prefix[lo]) / (hi - lo);

        var change = new double[interval.Length + 1];
        for (int idx = W; idx + W <= interval.Length; idx++)
        {
            double left = MeanOf(idx - W, idx), right = MeanOf(idx, idx + W);
            change[idx] = left > 0 ? Math.Abs(right - left) / left : 0;
        }

        var boundaries = new List<int>();
        int k = W;
        while (k + W <= interval.Length)
        {
            if (change[k] > changeThresholdRatio)
            {
                // Peak of this excursion = the step itself (the change ramps up and down around it).
                int peak = k;
                int j = k;
                while (j + W <= interval.Length && change[j] > changeThresholdRatio)
                {
                    if (change[j] > change[peak]) peak = j;
                    j++;
                }
                boundaries.Add(peak);
                // Refractory period: a section is at least minSectionBeats long anyway.
                k = Math.Max(j, peak + minSectionBeats);
            }
            else
            {
                k++;
            }
        }

        var sections = new List<TempoSection>();
        int start = 0;
        foreach (int boundary in boundaries.Concat(new[] { n }))
        {
            if (boundary - start >= minSectionBeats)
            {
                double bpm = SectionBpm(interval, start, boundary);
                if (bpm > 0)
                    sections.Add(new TempoSection(start, ticks[start], bpm));
            }
            start = boundary;
        }

        // Merge adjacent sections whose tempo is within the threshold (spurious splits).
        var result = new List<TempoSection>();
        foreach (var s in sections)
        {
            if (result.Count > 0 && Math.Abs(s.Bpm - result[^1].Bpm) / result[^1].Bpm < changeThresholdRatio)
                continue;
            result.Add(s);
        }

        if (result.Count > 1 && !SectionsAreReliable(result, interval, n))
        {
            // The beat tracker lost the beat rather than the music changing tempo: report one section
            // at the overall (folded) tempo. Callers then treat the track as steady, and the confidence
            // pass scores its grid low so it lands in "needs review" instead of "variable tempo".
            double mean = interval.Average();
            return mean > 0 ? new[] { new TempoSection(0, ticks[0], 60.0 / mean) } : Array.Empty<TempoSection>();
        }

        return result;
    }

    /// <summary>
    /// Tempo sections of a <b>clean</b> piecewise-constant grid — one the user built or Rekordbox's own
    /// (issue #226). Unlike <see cref="FitSections"/> (for noisy beat-tracker ticks) this reads the beat
    /// list literally: a new section starts where the spacing changes by more than
    /// <paramref name="toleranceSeconds"/> (2 ms covers Rekordbox's millisecond rounding) and stays
    /// changed for at least <paramref name="minSectionBeats"/> beats.
    /// </summary>
    public static IReadOnlyList<TempoSection> ExactSections(IReadOnlyList<double> beats, double toleranceSeconds = 0.002, int minSectionBeats = 4)
    {
        if (beats.Count < 2) return Array.Empty<TempoSection>();
        var result = new List<TempoSection>();
        int start = 0;
        double sum = beats[1] - beats[0];
        int count = 1;
        for (int i = 1; i < beats.Count - 1; i++)
        {
            double iv = beats[i + 1] - beats[i];
            double mean = sum / count;
            bool changed = Math.Abs(iv - mean) > toleranceSeconds;
            if (changed)
            {
                // A real change persists: the next few intervals agree with each other, not with the old run.
                int run = 1;
                while (run < minSectionBeats && i + run < beats.Count - 1 &&
                       Math.Abs(beats[i + run + 1] - beats[i + run] - iv) <= toleranceSeconds) run++;
                if (run >= minSectionBeats || i + run >= beats.Count - 1)
                {
                    result.Add(new TempoSection(start, beats[start], 60.0 / mean));
                    start = i;
                    sum = iv;
                    count = 1;
                    continue;
                }
            }
            sum += iv;
            count++;
        }
        result.Add(new TempoSection(start, beats[start], 60.0 / (sum / count)));
        return result;
    }

    /// <summary>
    /// Sections only describe a genuine variable-tempo track when they are clean (2026-11-11, real
    /// library: the 93 tracks still flagged after octave folding were all steady DnB whose raw ticks
    /// wander in breakdowns — the same tracks the fitter rejected as "no steady tempo"):
    /// at most 4 sections; each at least 64 beats (16 bars) and internally steady (coefficient of
    /// variation of its folded intervals ≤ 4% — frame quantisation alone is ~1.7%); and no two adjacent
    /// sections at a metric ratio (4:3, 3:2, 2:1 within 3%), which is the tracker locking to a dotted,
    /// triplet or half-time pulse — a real tempo change essentially never lands on those ratios.
    /// </summary>
    private static bool SectionsAreReliable(IReadOnlyList<TempoSection> sections, double[] foldedIntervals, int beatCount)
    {
        if (sections.Count > 4) return false;
        for (int s = 0; s < sections.Count; s++)
        {
            int start = sections[s].StartBeatIndex;
            int end = s + 1 < sections.Count ? sections[s + 1].StartBeatIndex : beatCount;
            if (end - start < 64) return false;

            int count = Math.Min(end - 1, foldedIntervals.Length) - start;
            if (count <= 1) return false;
            double mean = 0;
            for (int i = start; i < start + count; i++) mean += foldedIntervals[i];
            mean /= count;
            double variance = 0;
            for (int i = start; i < start + count; i++) variance += (foldedIntervals[i] - mean) * (foldedIntervals[i] - mean);
            if (mean <= 0 || Math.Sqrt(variance / count) / mean > 0.04) return false;

            if (s > 0)
            {
                double ratio = Math.Max(sections[s].Bpm, sections[s - 1].Bpm) / Math.Min(sections[s].Bpm, sections[s - 1].Bpm);
                foreach (double metric in new[] { 4.0 / 3.0, 1.5, 2.0 })
                    if (Math.Abs(ratio - metric) / metric < 0.03) return false;
            }
        }
        return true;
    }

    private static double SectionBpm(double[] interval, int startBeat, int endBeat)
    {
        // The section spans beats [startBeat, endBeat); its intervals are interval[startBeat .. endBeat-2].
        // Average spacing (sum of intervals / count) = (last beat − first beat) / count: immune to the
        // frame quantisation that makes any single interval (and so a median) off by up to ~2%.
        int count = endBeat - startBeat - 1;
        if (count <= 0) return 0;
        double sum = 0;
        for (int i = startBeat; i < startBeat + count; i++) sum += interval[i];
        double mean = sum / count;
        return mean > 0 ? 60.0 / mean : 0;
    }

    /// <summary>Sub-bass and structural-stripping events used to decide the downbeat (see <see cref="EstimateBarPhase"/>).</summary>
    public sealed record StructuralEvents(
        IReadOnlyList<double> BassReturns,
        IReadOnlyList<double> BassDropouts,
        IReadOnlyList<double>? StrippingReturns = null);

    /// <summary>
    /// Picks the bar phase (which of 4 beats is the downbeat) that best lines up arrangement
    /// transitions (sub-bass returns, structural-stripping returns, and sub-bass dropouts) with bar
    /// lines. Arrangement changes land on the "1" of a bar, which a generic beat tracker's first tick
    /// or a kick-energy test over the first few ticks can't tell apart. Events are weighted by source
    /// reliability (measured on CF3 #605: compensated bass returns 62.9% Bar 1 — using
    /// <see cref="SLSKDONET.Engine.Analysis.SubBassDropoutEngine.ReturnWindowCompensationSeconds"/> —
    /// stripping returns 50.5% Bar 1, unshifted bass dropouts 35.3% Bar 1) and by how close they sit
    /// to a beat. Returns null when there are too few events to decide.
    /// </summary>
    public static int? EstimateBarPhase(Fit fit, StructuralEvents events)
    {
        var weightedPositions = EnumerateBarPhaseEvents(events, fit.PhaseSeconds, fit.PeriodSeconds);
        if (weightedPositions.Count < 3) return null;

        var scores = new double[4];
        foreach (var (pos, sourceWeight) in weightedPositions)
        {
            long nearestBeat = (long)Math.Round(pos);
            double beatDistance = Math.Abs(pos - nearestBeat);
            if (beatDistance > 0.35) continue; // not on a beat at all — no bar information
            double weight = sourceWeight * (1.0 - beatDistance / 0.35);
            scores[(int)(((nearestBeat % 4) + 4) % 4)] += weight;
        }

        int best = Array.IndexOf(scores, scores.Max());
        double total = scores.Sum();
        // Require a clear winner — ties/flat scores mean the events don't carry bar information.
        if (total <= 0 || scores[best] < total * 0.4) return null;
        return best;
    }

    /// <summary>
    /// How well the stored grid's bar phase is supported by the music (issue #221): the weighted share
    /// of arrangement events (sub-bass returns, stripping returns, dropouts) that fall on a bar line
    /// of the grid anchored at <paramref name="downbeatSeconds"/>, 0–1. Uses the same event weighting
    /// as <see cref="EstimateBarPhase"/>. Null when there are too few on-beat events to say.
    /// </summary>
    public static double? BarPhaseAgreement(double periodSeconds, double downbeatSeconds, StructuralEvents events)
    {
        if (periodSeconds <= 0) return null;
        var weightedPositions = EnumerateBarPhaseEvents(events, downbeatSeconds, periodSeconds, minTimestamp: 0);

        double onBar = 0, total = 0;
        int counted = 0;
        foreach (var (pos, sourceWeight) in weightedPositions)
        {
            long nearestBeat = (long)Math.Round(pos);
            double beatDistance = Math.Abs(pos - nearestBeat);
            if (beatDistance > 0.35) continue;
            double weight = sourceWeight * (1.0 - beatDistance / 0.35);
            total += weight;
            counted++;
            if (((nearestBeat % 4) + 4) % 4 == 0) onBar += weight;
        }
        return counted >= 3 && total > 0 ? onBar / total : null;
    }

    private static List<(double BeatPosition, double Weight)> EnumerateBarPhaseEvents(
        StructuralEvents events, double anchorSeconds, double periodSeconds, double? minTimestamp = null)
    {
        double floor = minTimestamp ?? anchorSeconds;
        var list = new List<(double, double)>(
            events.BassReturns.Count + events.BassDropouts.Count + (events.StrippingReturns?.Count ?? 0));

        foreach (var t in events.BassReturns)
        {
            double adjusted = t + SLSKDONET.Engine.Analysis.SubBassDropoutEngine.ReturnWindowCompensationSeconds;
            if (adjusted > floor) list.Add(((adjusted - anchorSeconds) / periodSeconds, 2.0));
        }
        if (events.StrippingReturns != null)
        {
            foreach (var t in events.StrippingReturns)
                if (t > floor) list.Add(((t - anchorSeconds) / periodSeconds, 1.5));
        }
        foreach (var t in events.BassDropouts)
        {
            if (t > floor) list.Add(((t - anchorSeconds) / periodSeconds, 1.0));
        }
        return list;
    }

    /// <summary>Structural events already stored on <paramref name="features"/> (see <see cref="EstimateBarPhase"/>).</summary>
    public static StructuralEvents StructuralEventsFrom(AudioFeaturesEntity features)
    {
        var a = SLSKDONET.Engine.Analysis.AnalysisPipelineResultBuilder.Build(features);
        return new StructuralEvents(a.SubBassReturnTimestamps, a.SubBassDropoutTimestamps, a.StructuralStrippingReturnTimestamps);
    }

    /// <summary>
    /// True when the grid's beats are spaced at <paramref name="bpm"/> (or half or double it), so a
    /// player syncing to that BPM stays on these beats: at least 90 % of the gaps within 0.5 % of the
    /// beat. A grid with fewer than 16 gaps isn't judged. Real grids vary by at most 0.25 % (Rekordbox
    /// stores whole milliseconds); 0.5 % is already a 110 ms slide over 16 bars at 174 BPM.
    ///
    /// Grids that fail are raw beat-tracker output that the fitter could not turn into one tempo:
    /// gaps flipping between frame-quantised values (172.27 / 178.2 around 174 BPM) and wandering
    /// through intros, stored with one of those values as the BPM. On a real library (2026-12-22)
    /// 4,749 of 4,831 grids matched 100 % and the other 82 under 75 %, nothing in between; a pair
    /// with one of those 82 slid more than an eighth of a beat apart within 16 bars of a mix.
    /// </summary>
    public static bool HoldsBpm(IReadOnlyList<double> ticks, double bpm)
    {
        const double GapTolerance = 0.005;
        if (bpm <= 0 || ticks.Count < 17) return true;
        double beat = 60.0 / bpm;
        int gaps = 0, matching = 0;
        for (int i = 1; i < ticks.Count; i++)
        {
            double gap = ticks[i] - ticks[i - 1];
            if (gap <= 0) continue;
            gaps++;
            if (Math.Abs(gap / beat - 1) < GapTolerance || Math.Abs(gap / (beat / 2) - 1) < GapTolerance || Math.Abs(gap / (beat * 2) - 1) < GapTolerance)
                matching++;
        }
        return gaps < 16 || matching >= 0.9 * gaps;
    }

    /// <summary>Parses stored <see cref="AudioFeaturesEntity.BeatGridJson"/>; empty on any failure.</summary>
    public static double[] ParseTicks(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "[]") return Array.Empty<double>();
        try { return JsonSerializer.Deserialize<double[]>(json) ?? Array.Empty<double>(); }
        catch (JsonException) { return Array.Empty<double>(); }
    }

    /// <summary>
    /// Returns the period (within ±4% of <paramref name="roughPeriod"/>) where the most ticks fall
    /// close to a single phase, plus that phase. Coarse-to-fine: a scan in 2e-4 relative steps finds
    /// the right neighbourhood, then a tight-tolerance scan in 4e-5 steps (~0.01 BPM at DnB tempo)
    /// pins it — ~4x cheaper than one fine scan over the whole range (~160 ms/track, too slow for a
    /// library pass) with the same measured accuracy. A coarser first pass (4e-4, wide window) was
    /// faster still but measurably less accurate (86% → 80% of tracks within 0.1 BPM).
    /// </summary>
    private static (double Period, double Phase) ConsensusPeriod(IReadOnlyList<double> ticks, double roughPeriod)
    {
        var (coarse, _) = ScanPeriods(ticks, roughPeriod, -0.04, 0.04, 2e-4, windowBins: 8);
        return ScanPeriods(ticks, coarse, -4e-4, 4e-4, 4e-5, windowBins: 6);
    }

    /// <summary>Circular phase histogram per candidate period; score = ticks inside the best ±windowBins/100-beat window.</summary>
    private static (double Period, double Phase) ScanPeriods(
        IReadOnlyList<double> ticks, double centre, double relFrom, double relTo, double relStep, int windowBins)
    {
        const int Bins = 100;
        int Window = windowBins;
        var hist = new int[Bins];
        double bestPeriod = centre, bestPhase = ticks[0];
        int bestScore = -1;

        for (double rel = relFrom; rel <= relTo + 1e-12; rel += relStep)
        {
            double p = centre * (1 + rel);
            Array.Clear(hist);
            for (int i = 0; i < ticks.Count; i++)
            {
                double frac = ticks[i] / p;
                frac -= Math.Floor(frac);
                hist[Math.Min(Bins - 1, (int)(frac * Bins))]++;
            }

            // Best circular window of 2·Window+1 bins.
            int window = 0;
            for (int k = -Window; k <= Window; k++) window += hist[(k + Bins) % Bins];
            int best = window, bestBin = 0;
            for (int c = 1; c < Bins; c++)
            {
                window += hist[(c + Window) % Bins] - hist[(c - Window - 1 + Bins) % Bins];
                if (window > best) { best = window; bestBin = c; }
            }

            if (best > bestScore)
            {
                bestScore = best;
                bestPeriod = p;
                bestPhase = (bestBin + 0.5) / Bins * p;
            }
        }
        return (bestPeriod, bestPhase);
    }

    private static (double A, double B) LeastSquares(IReadOnlyList<double> t, long[] n, bool[]? include)
    {
        double sn = 0, st = 0, snn = 0, snt = 0;
        int count = 0;
        for (int i = 0; i < t.Count; i++)
        {
            if (include is not null && !include[i]) continue;
            sn += n[i]; st += t[i]; snn += (double)n[i] * n[i]; snt += n[i] * t[i];
            count++;
        }
        double denom = count * snn - sn * sn;
        if (count < 2 || denom <= 0) return (0, 0);
        double b = (count * snt - sn * st) / denom;
        return ((st - b * sn) / count, b);
    }
}
