using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SLSKDONET.Data;
using SLSKDONET.Data.Entities;
using SLSKDONET.Engine.Analysis;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Timeline;

namespace SLSKDONET.Engine.Cueing;

/// <summary>Generated cue rows plus whether they were allowed to replace the stored automatic set.</summary>
public sealed record CueGenerationWriteResult(List<CuePointEntity> Cues, CueSetWriteStatus Status);

/// <summary>Which of <see cref="CueGenerationService"/>'s priority paths produced a cue set.</summary>
public enum CueGenerationPath
{
    None,
    /// <summary>Path 1: phrase segments (Rekordbox PSSI or heuristic structure).</summary>
    PhraseSegments,
    /// <summary>Phrase segments existed but were rejected (too few drops / low coverage) in favour of DSP.</summary>
    DspPhraseRejected,
    /// <summary>Path 2: sub-bass / spectral-flux DSP signals only.</summary>
    Dsp,
    /// <summary>Path 3: transient clustering + IntentClassifier.</summary>
    Heuristic,
}

/// <summary>
/// Generates and persists the 8 standard structural DJ cues for a track.
///
/// Priority system:
///   1. Phrase segments (Rekordbox's own analysis, or heuristic sections) — best accuracy
///      (heuristic sections only when the waveform shows no bass returns)
///   2. Bass returns in the waveform (WaveformDropFinder), then sub-bass
///      returns + spectral flux novelty signatures                    — DSP-grade
///   3. Heuristic transient clustering with IntentClassifier           — fallback
///
/// Slot map (always 8 cues):
///   #1 First Downbeat (Intro)
///   #2 First Build / Mix-In
///   #3 First Breakdown
///   #4 First Drop
///   #5 Second Breakdown / Bridge
///   #6 Second Drop
///   #7 Mix-Out Warning
///   #8 Outro / Final Beat
/// </summary>
public sealed class CueGenerationService
{
    private readonly IDbContextFactory<AppDbContext> _contextFactory;
    private readonly IntentClassifier _classifier;
    private readonly BreakbeatAnalysisStrategy? _breakbeatStrategy;
    private readonly FourOnTheFloorAnalysisStrategy? _fourOnFloorStrategy;
    private readonly BassMusicAnalysisStrategy? _bassMusicStrategy;
    private readonly ILogger<CueGenerationService>? _logger;

    /// <summary>
    /// Phrase segments must cover at least this fraction of the track's duration to be trusted
    /// for drop placement, regardless of how clean the candidates found within that coverage
    /// look — a source (verified case: RekordboxPSSI) can stop analysing partway through a track
    /// while still reporting exactly 2 well-formed "Drop" candidates entirely within the covered
    /// portion, saying nothing about whether a real drop exists in the untouched remainder.
    ///
    /// Deliberately conservative (an analyzed MINORITY of the track, not merely "less than a
    /// generous 75%"): a higher cutoff was tried and reverted after it regressed a real library
    /// track (Basstripper - Hazmat) whose RekordboxPSSI coverage was genuinely incomplete (53%)
    /// but whose covered portion still contained the correct drop (4.1s from the real cue) —
    /// rerouting to DSP for that track landed on worse independent candidates (47.1s off). This
    /// mirrors the earlier lesson from the DSP-corroboration-gate regression on Metrik -
    /// Simulation: neither source is uniformly more reliable than the other, so the bar for
    /// distrusting an otherwise-internally-clean source must be high — "most of the track was
    /// never analysed at all" (verified case: Chase & Status, 48%), not merely "not everything".
    /// </summary>
    private const double MinPhraseCoverageRatio = 0.50;

    public CueGenerationService(
        IDbContextFactory<AppDbContext> contextFactory,
        BreakbeatAnalysisStrategy? breakbeatStrategy = null,
        FourOnTheFloorAnalysisStrategy? fourOnFloorStrategy = null,
        BassMusicAnalysisStrategy? bassMusicStrategy = null,
        ILogger<CueGenerationService>? logger = null)
    {
        _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
        _classifier = new IntentClassifier();
        _breakbeatStrategy = breakbeatStrategy;
        _fourOnFloorStrategy = fourOnFloorStrategy;
        _bassMusicStrategy = bassMusicStrategy;
        _logger = logger;
    }

    // ── Public API ──────────────────────────────────────────────────────────

    /// <summary>
    /// Bars before each drop for its build-in cues, from the app's cue template (genre, bpm → bars).
    /// Set at startup from AppConfig (see App.axaml.cs); defaults to the DnB template (−16 −8),
    /// which is what a real DJ library of 312 hand-cued tracks used.
    /// </summary>
    public Func<string?, double, IReadOnlyList<int>> CountdownBars { get; set; } = (_, _) => new[] { 16, 8 };

    /// <summary>Countdowns as memory cues (the editors' app-wide setting, read at generation time).</summary>
    public Func<bool> CountdownsAsMemoryCues { get; set; } = () => false;

    /// <summary>Bars after the last drop where [OUT] is placed (read at generation time, default 32).</summary>
    public Func<string?, int> OutBarsAfterLastDrop { get; set; } = _ => DropCountdownCues.OutBarsAfterLastDrop;

    /// <summary>Optional bar offsets after each drop placed as memory cues (read at generation time).</summary>
    public Func<string?, IReadOnlyList<int>> PostDropBars { get; set; } = _ => Array.Empty<int>();

    /// <param name="skipIfManualDrops">Background analysis passes true: once the DJ has placed drops
    /// by hand, their cues own the track and no auto cues are added back on re-analysis. The explicit
    /// "Regenerate Cues" passes false.</param>
    public async Task<CueGenerationWriteResult> GenerateAndPersistCuesAsync(
        string trackHash,
        AnalysisPipelineResult analysis,
        double downbeatAnchor,
        double? vocalStart = null,
        double? vocalEnd = null,
        double? vocalIntensity = null,
        CancellationToken ct = default,
        bool skipIfManualDrops = false)
    {
        using (var protectionDb = await _contextFactory.CreateDbContextAsync(ct))
        {
            var protection = await CueSetProtectionRules.GetInfoAsync(protectionDb, trackHash, ct).ConfigureAwait(false);
            if (protection.IsLocked)
            {
                _logger?.LogInformation("Cue generation skipped for {Hash}: cue set is locked ({Reason}).", trackHash, protection.Reason);
                return new CueGenerationWriteResult(new List<CuePointEntity>(), CueSetWriteStatus.Locked);
            }
        }

        if (skipIfManualDrops)
        {
            using var check = await _contextFactory.CreateDbContextAsync(ct);
            if (await check.CuePoints.AnyAsync(c => c.TrackUniqueHash == trackHash && !c.IsAutoGenerated && c.Type == CuePointType.Drop, ct))
                return new CueGenerationWriteResult(new List<CuePointEntity>(), CueSetWriteStatus.Written);
        }
        var cues = GenerateCues(trackHash, analysis, downbeatAnchor, vocalStart, vocalEnd, vocalIntensity);
        var write = await ReplaceAutoCuesAsync(trackHash, cues, ct);
        return new CueGenerationWriteResult(cues, write.Status);
    }

    /// <summary>Replaces the track's auto-generated cues with <paramref name="cues"/>; cues the
    /// user placed or edited (IsAutoGenerated = false) are never touched, and auto cues that
    /// collide with a locked cue's timestamp, section-marker role, or hot-cue pad give way.</summary>
    public async Task<CueSetWriteResult> ReplaceAutoCuesAsync(string trackHash, List<CuePointEntity> cues, CancellationToken ct = default)
    {
        using var db = await _contextFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var protection = CueSetProtectionRules.ToInfo(
            await CueSetProtectionRules.FindAsync(db, trackHash, ct).ConfigureAwait(false));
        if (protection.IsLocked)
        {
            _logger?.LogInformation("Automatic cue replacement skipped for {Hash}: cue set is locked ({Reason}).", trackHash, protection.Reason);
            return CueSetWriteResult.Locked(protection);
        }

        var existingAll = await db.CuePoints
            .Where(c => c.TrackUniqueHash == trackHash)
            .ToListAsync(ct);

        var existingAuto = existingAll.Where(c => c.IsAutoGenerated).ToList();
        var locked = existingAll.Where(c => !c.IsAutoGenerated).ToList();
        var mergedAuto = MergeWithLockedCues(locked, cues);

        db.CuePoints.RemoveRange(existingAuto);
        await db.CuePoints.AddRangeAsync(mergedAuto, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return CueSetWriteResult.Ok(protection);
    }

    /// <summary>
    /// Filters and adjusts newly generated auto cues against locked user/imported cues
    /// (<see cref="CuePointEntity.IsAutoGenerated"/> == false). Locked cues always win:
    /// duplicate section markers and auto cues within 1.0 s of a locked cue are skipped, and any
    /// auto cue claiming a pad held by a locked cue is demoted to a memory cue (<c>SlotIndex = -1</c>).
    /// </summary>
    internal static List<CuePointEntity> MergeWithLockedCues(
        IReadOnlyList<CuePointEntity> locked,
        IReadOnlyList<CuePointEntity> generated)
    {
        if (locked.Count == 0) return new List<CuePointEntity>(generated);

        var lockedPads = locked
            .Where(c => !c.IsLoop && c.SlotIndex >= 0)
            .Select(c => c.SlotIndex)
            .ToHashSet();

        var lockedSectionTypes = locked
            .Where(c => c.Type is CuePointType.MixIn or CuePointType.MixOut or CuePointType.IntroEnd or CuePointType.OutroStart)
            .Select(c => c.Type)
            .ToHashSet();

        var result = new List<CuePointEntity>(generated.Count);
        foreach (var auto in generated)
        {
            if (lockedSectionTypes.Contains(auto.Type))
                continue;

            bool isSectionMarker = auto.Type is CuePointType.MixIn or CuePointType.MixOut or CuePointType.IntroEnd or CuePointType.OutroStart;
            if (!isSectionMarker && locked.Any(u => u.IsLoop == auto.IsLoop && Math.Abs(u.TimestampInSeconds - auto.TimestampInSeconds) < 1.0))
                continue;

            if (!auto.IsLoop && auto.SlotIndex >= 0 && lockedPads.Contains(auto.SlotIndex))
                auto.SlotIndex = -1;

            result.Add(auto);
        }

        return result;
    }

    public List<CuePointEntity> GenerateCues(
        string trackHash,
        AnalysisPipelineResult analysis,
        double downbeatAnchor,
        double? vocalStart = null,
        double? vocalEnd = null,
        double? vocalIntensity = null,
        CueGenerationProfile? profile = null)
        => GenerateCuesWithPath(trackHash, analysis, downbeatAnchor, vocalStart, vocalEnd, vocalIntensity, profile).Cues;

    /// <summary>
    /// Same as <see cref="GenerateCues"/>, but also reports which of the three priority paths
    /// produced the cues — used by the cue accuracy benchmark (Tests/CueBenchmark) to break
    /// results down per path, since a change can help one path while regressing another.
    /// </summary>
    public (List<CuePointEntity> Cues, CueGenerationPath Path) GenerateCuesWithPath(
        string trackHash,
        AnalysisPipelineResult analysis,
        double downbeatAnchor,
        double? vocalStart = null,
        double? vocalEnd = null,
        double? vocalIntensity = null,
        CueGenerationProfile? profile = null)
    {
        profile ??= CueGenerationProfiles.Balanced;
        double duration = analysis.DurationSeconds;
        double bpm = analysis.Bpm;
        if (duration <= 0 || bpm <= 0) return (new List<CuePointEntity>(), CueGenerationPath.None);

        var waveformDrops = WaveformDropFinder.Find(
            analysis.Waveform, analysis.WaveformSampleCount, duration, bpm, downbeatAnchor,
            analysis.BeatTimes, analysis.TrustBarPhase);
        bool dspSignalsAvailable = waveformDrops.Count >= 1 || analysis.SubBassReturnTimestamps.Count >= 1 || analysis.NoveltyDropSignatures.Count >= 1;

        (List<CuePointEntity> Cues, CueGenerationPath Path) Done(List<CuePointEntity> cues, CueGenerationPath path)
        {
            ShadowScoreCues(trackHash, analysis, cues, path);
            return (cues, path);
        }

        // Experimental profiles force one existing path; Balanced keeps the production cascade.
        if (profile.Strategy == CueGenerationStrategy.Heuristic)
        {
            return Done(GenerateCuesHeuristic(
                trackHash, analysis, downbeatAnchor, duration, bpm, vocalStart, vocalEnd, vocalIntensity),
                CueGenerationPath.Heuristic);
        }
        if (profile.Strategy == CueGenerationStrategy.Dsp)
        {
            return Done(GenerateCuesDsp(trackHash, analysis, downbeatAnchor, duration, bpm, waveformDrops), CueGenerationPath.Dsp);
        }
        if (profile.Strategy == CueGenerationStrategy.Phrase && analysis.PhraseSegments is { Count: >= 2 })
        {
            var forcedSegments = SanitizeSegments(analysis.PhraseSegments, bpm);
            return Done(GenerateCuesFromPhraseSegments(
                trackHash, forcedSegments, duration, bpm, downbeatAnchor,
                analysis.SubBassReturnTimestamps, analysis.Genre, profile.UseDspRescue, analysis.MusicStartSeconds, analysis.DropRuleGenre, analysis.BeatTimes),
                CueGenerationPath.PhraseSegments);
        }

        // ── Path 1: phrase segments (Rekordbox PSSI / heuristic structure) ──
        if (analysis.PhraseSegments is { Count: >= 2 })
        {
            var sanitized = SanitizeSegments(analysis.PhraseSegments, bpm);
            int realDropCount = sanitized.Count(s => Is(s, "Drop"));

            // Phrase-segment data is only trustworthy for drop placement when it actually
            // identifies both real drops. Fragmented/corrupted phrase metadata (verified case:
            // Rekordbox PSSI data for a track that split into 8 disjoint "restart" runs after
            // sanitization, leaving only 1 real drop in the winning run) can survive
            // sanitization with 0 or 1 real drop remaining. In that case independent DSP
            // signals (sub-bass/novelty, computed straight from the audio and unaffected by
            // bad phrase metadata) are a strictly better source for drop timing than falling
            // back to a pure duration-based guess (duration*0.35, drop1+24 bars). Only reroute
            // when DSP signals actually exist — otherwise keep the guess, since some cue
            // placement beats none.
            //
            // Deliberately NOT cross-validating phrase drop candidates against DSP signals
            // beyond this count check (tried and reverted): DSP sub-bass/novelty data is not
            // uniformly more trustworthy than phrase data — verified case: Metrik - Simulation's
            // phrase data placed both real drops correctly (within 0.4s of the DJ's own hand-set
            // cue), but its SubBassReturnTimestamps were noisy false-positive artifacts evenly
            // spaced ~2.75s apart nowhere near either real drop. A "must be corroborated by DSP"
            // gate rejected the good phrase data in favor of the bad DSP data and measurably
            // regressed the 64-track validation sample (within-1s 35%→27%, median offset
            // 2.79s→4.46s) despite fixing one other track. Trust whichever source actually
            // found 2 candidates; don't second-guess a source that succeeded using a source that
            // might itself be wrong.
            //
            // Separately: phrase data can look internally clean (exactly 2 well-formed drop
            // candidates) while still only covering a fraction of the track — verified case: a
            // RekordboxPSSI-sourced track where Rekordbox's own phrase-structure analysis simply
            // stopped tagging at beat 291 (~107s) of a 243s track (confirmed against the raw PSSI
            // tag directly — every entry's Kind mapped cleanly, so nothing was being dropped by
            // our label filter; Rekordbox itself never analysed the back two-thirds of the file,
            // likely an extended outro/breakdown/VIP section its phrase model didn't recognise).
            // Two "clean" drops found entirely within the analysed first half say nothing about
            // whether a real, later drop exists in the untouched remainder — so incomplete
            // coverage is treated as untrustworthy the same way too few drops is, independent of
            // how clean the candidates within that coverage look.
            double phraseCoverageEnd = sanitized.Count > 0 ? sanitized.Max(s => s.Start + s.Duration) : 0;
            bool phraseCoverageIncomplete = phraseCoverageEnd < duration * MinPhraseCoverageRatio;

            // ORBIT's own rule-based sections place drops far less accurately than the bass returns in
            // the waveform; your own phrases and Rekordbox's stay in charge.
            bool waveformKnowsBetter = waveformDrops.Count >= 1 &&
                analysis.PhraseSegments.All(s => string.Equals(s.Source, "Heuristic", StringComparison.OrdinalIgnoreCase));

            if ((realDropCount >= 2 && !phraseCoverageIncomplete && !waveformKnowsBetter) || !dspSignalsAvailable)
            {
                return Done(GenerateCuesFromPhraseSegments(
                    trackHash, sanitized, duration, bpm, downbeatAnchor, analysis.SubBassReturnTimestamps, analysis.Genre,
                    musicStartSeconds: analysis.MusicStartSeconds, dropRuleGenre: analysis.DropRuleGenre, beatTimes: analysis.BeatTimes),
                    CueGenerationPath.PhraseSegments);
            }

            return Done(GenerateCuesDsp(trackHash, analysis, downbeatAnchor, duration, bpm, waveformDrops), CueGenerationPath.DspPhraseRejected);
        }

        // ── Path 2: Sub-bass DSP (no AI needed — uses computed energy signals)
        if (dspSignalsAvailable)
        {
            return Done(GenerateCuesDsp(trackHash, analysis, downbeatAnchor, duration, bpm, waveformDrops), CueGenerationPath.Dsp);
        }

        // ── Path 3: Heuristic fallback (transient clustering + IntentClassifier)
        return Done(GenerateCuesHeuristic(
            trackHash, analysis, downbeatAnchor, duration, bpm, vocalStart, vocalEnd, vocalIntensity),
            CueGenerationPath.Heuristic);
    }

    // ── ML Path: phrase-segment-driven cue placement ────────────────────────

    private List<CuePointEntity> GenerateCuesFromPhraseSegments(
        string trackHash,
        IReadOnlyList<PhraseSegment> segments,
        double duration,
        double bpm,
        double downbeatAnchor,
        IReadOnlyList<double>? dspReturns = null,
        string? genre = null,
        bool useDspRescue = true,
        double? musicStartSeconds = null,
        string? dropRuleGenre = null,
        IReadOnlyList<double>? beatTimes = null)
    {
        // Callers pass already-sanitized segments (GenerateCues runs SanitizeSegments once up
        // front to decide between this path and the DSP path) — re-sanitizing here would be
        // redundant, and SanitizeSegments is not idempotence-sensitive but there's no reason to
        // pay for it twice.
        double bar = 60.0 / bpm * 4;

        // Collect typed segment starts
        var intros = segments.Where(s => Is(s, "Intro")).ToList();
        var outros = segments.Where(s => Is(s, "Outro")).ToList();

        // Exactly two real drop sections per track — not one per surviving "Drop" segment.
        // SanitizeSegments already merges back-to-back repeats of the same drop into one section,
        // but a short, isolated mislabeled blip (e.g. a single 5-second callback hit between two
        // Builds) still shows up as its own separate entry and would otherwise be picked as "the"
        // second drop ahead of the real, much longer one that comes after it.
        var drops = segments.Where(s => Is(s, "Drop")).OrderBy(s => s.Start).ToList();
        if (drops.Count > 2)
        {
            // Two contiguous (back-to-back, zero/near-zero gap) "Drop" entries are very likely
            // fragments of the SAME physical drop section that SanitizeSegments' merge step
            // couldn't fully combine because doing so would exceed its cluster-duration cap (that
            // cap exists to stop a genuinely fragmented/duplicated timeline from collapsing into
            // one absurd multi-hundred-second blob — a different failure mode). Left ungrouped,
            // those same-section fragments look like 2+ separate, comparably-sized candidates to
            // duration ranking. Verified case: Brk - Obsession's real first drop was split into
            // two ~44s back-to-back fragments (44.49-88.63, 88.63-132.90) that individually
            // out-ranked the track's real, later second drop — picking two fragments of drop 1
            // instead of drop 1 + drop 2. Group contiguous runs and rank by the GROUP's total
            // span (not any single fragment's duration), using each group's earliest segment as
            // its representative time — a real drop section spans many bars, a mislabeled blip
            // doesn't, and this way a fragmented-but-long section still outranks a short one.
            const double ContiguousGapToleranceSeconds = 2.0;
            var groups = new List<List<PhraseSegment>> { new() { drops[0] } };
            for (int i = 1; i < drops.Count; i++)
            {
                var lastInGroup = groups[^1][^1];
                double prevEnd = lastInGroup.Start + lastInGroup.Duration;
                if (drops[i].Start <= prevEnd + ContiguousGapToleranceSeconds)
                    groups[^1].Add(drops[i]);
                else
                    groups.Add(new List<PhraseSegment> { drops[i] });
            }

            // The representative kept for each group must report the GROUP's true total span as
            // its Duration, not just its first fragment's own (much shorter) Duration — otherwise
            // "where does drop 1's section actually end" (needed below to anchor drop 2's
            // fallback estimate) silently collapses to wherever the first fragment happens to end,
            // understating a fragmented drop section's real length by as much as 4x.
            drops = groups
                .Select(g => (Representative: g[0], TotalSpan: g[^1].Start + g[^1].Duration - g[0].Start))
                .OrderByDescending(g => g.TotalSpan)
                .Take(2)
                .Select(g => new PhraseSegment
                {
                    Label = g.Representative.Label,
                    Start = g.Representative.Start,
                    Duration = (float)g.TotalSpan,
                    Confidence = g.Representative.Confidence,
                })
                .OrderBy(s => s.Start)
                .ToList();
        }

        double introTime = intros.Count > 0
            ? SnapToBar(intros[0].Start, bpm, downbeatAnchor)
            : downbeatAnchor;
        introTime = SLSKDONET.Services.AudioAnalysis.MusicStartIntroAnchor.Resolve(musicStartSeconds, introTime, bpm);

        double drop1Time = drops.Count > 0
            ? SnapToBeat(drops[0].Start, bpm, downbeatAnchor, beatTimes)
            : duration * 0.35;
        float drop1Confidence = drops.Count > 0 ? 0.95f : 0.55f;

        // Rekordbox's own phrase classifier sometimes never tags an early section as "Chorus" at
        // all for a given track (verified against real Rekordbox-cued tracks: several had zero
        // Drop-labeled phrase segments before 130-170s despite a real, DJ-marked first drop
        // 50-100s earlier) — the realDropCount/coverage gate above doesn't catch this case because
        // the LATE candidates it does find can still look "clean" (2 well-formed segments, full
        // coverage). This is a much narrower correction than the "DSP must corroborate phrase
        // data" gate tried and reverted above (which regressed a 64-track sample by rejecting good
        // phrase data for noisy DSP data): it only ever moves drop1Time EARLIER, only by this much
        // (>30s), and only when a DSP candidate sits in a plausible first-drop window — it never
        // touches drop1Time when phrase data already found something reasonably early, and never
        // touches drop2Time at all.
        if (useDspRescue && drops.Count > 0 && dspReturns is { Count: > 0 })
        {
            double earliestPlausible = Math.Max(10.0, duration * 0.08);
            double latestPlausible = duration * 0.55;

            // A sub-bass return inside the intro — or inside the final build that leads into
            // the phrase drop — is a build/intro event, not a drop. Keep the phrase drop unless
            // the independent return is already outside both. Verified case: A Little Sound -
            // I Just Can't Get Enough (175 BPM) has its real structural drop at 56.0s, a phrase
            // drop at 65.8s, and a sub-bass return at 23.2s inside the 21.9-56.0s build. Without
            // this guard the rescue moved Drop 1 to 23.3s.
            double introEndSeconds = intros.Count > 0
                ? intros[0].Start + intros[0].Duration
                : 0.0;
            var finalBuild = segments
                .Where(s => Is(s, "Build") && s.Start < drop1Time && s.Start + s.Duration >= drop1Time - bar)
                .OrderByDescending(s => s.Start)
                .FirstOrDefault();
            double finalBuildStart = finalBuild is not null ? finalBuild.Start : double.PositiveInfinity;

            var earlierDsp = dspReturns
                .Where(t => t >= earliestPlausible
                    && t <= latestPlausible
                    && t < drop1Time - 30.0
                    && t >= introEndSeconds
                    && t < finalBuildStart)
                .OrderBy(t => t)
                .FirstOrDefault();
            if (earlierDsp > 0)
            {
                drop1Time = SnapToBeat(earlierDsp, bpm, downbeatAnchor, beatTimes);
                drop1Confidence = 0.7f;
            }
        }

        double drop2Time;
        float drop2Confidence;
        if (drops.Count >= 2)
        {
            drop2Time = SnapToBeat(drops[1].Start, bpm, downbeatAnchor, beatTimes);
            drop2Confidence = 0.95f;
        }
        else
        {
            // Only one "Drop" phrase was tagged — common when the analysis source treats the
            // second half of the track as a repeat of the same section rather than a distinct
            // one. The old fallback (a blind "24 bars after drop 1" guess) was measured against
            // 101 real Rekordbox-cued tracks and landed a median ~98s from the nearest real cue —
            // DnB/EDM tracks vary far too much in drop-to-drop spacing for a fixed bar count to
            // work. The last already-decoded "Breakdown" segment ending after drop 1 is real
            // structural data (not a new detection pass — SanitizeSegments/PhraseSegments already
            // carry it), and its end is where the build back into the next drop begins, so it's a
            // much better anchor than arithmetic.
            var breakdownAfterDrop1 = segments
                .Where(s => Is(s, "Breakdown") && s.Start > drop1Time)
                .OrderBy(s => s.Start)
                .LastOrDefault();
            if (breakdownAfterDrop1 != null)
            {
                drop2Time = SnapToBeat(breakdownAfterDrop1.Start + breakdownAfterDrop1.Duration, bpm, downbeatAnchor);
                drop2Confidence = 0.75f;
            }
            else
            {
                // No Breakdown segment either — last resort is genre-typical arithmetic. The OLD
                // constant here (24 bars from drop 1's START) was measured against 101 real
                // Rekordbox-cued tracks and landed a median ~98s off — far too short for any of
                // these genres' actual structure. Anchor from drop 1's SECTION END (now a real,
                // correctly-computed span after the fragment-grouping fix above — not just its
                // first fragment's own duration) plus a genre-typical mid-section+breakdown+rebuild
                // length (see GetDrop2GapBars).
                double drop1SectionEnd = drops.Count > 0 ? drops[0].Start + drops[0].Duration : drop1Time;
                drop2Time = SnapToBar(drop1SectionEnd + bar * GetDrop2GapBars(genre), bpm, downbeatAnchor);
                drop2Confidence = 0.5f;
            }
        }

        bool outroFound = outros.Count > 0;
        double outroTime = outroFound
            ? SnapToBar(outros[0].Start, bpm, downbeatAnchor)
            : SnapToBar(duration - bar * 8, bpm, downbeatAnchor);
        float outroConfidence = outroFound ? 0.9f : 0.6f;

        return BuildDropApproachCueSet(
            trackHash, bpm, introTime,
            drop1Time, drop1Confidence, drop2Time, drop2Confidence,
            outroTime, outroConfidence, outroFound, dropRuleGenre ?? genre, downbeatAnchor, duration);
    }

    /// <summary>
    /// Builds the cue set from the confirmed anchor points in the same layout the cue editors use
    /// (Engine.Cueing.DropCountdownCues): Intro (memory cue); for each drop its build-in cues from the
    /// cue template ([IN -16] [IN -8] for DnB, −32 −16 for house, −8 −4 for hip-hop…) and the drop
    /// itself on pads A–C / D–F; [OUT] on pad G. Build-in positions are pure bar arithmetic back
    /// from the drop — a real DJ library of 312 hand-cued tracks placed them exactly 16 and 8 bars
    /// before each drop, never at the drop itself.
    ///
    /// [OUT] is the detected outro when it leaves at least 16 bars to mix out; otherwise 32 bars
    /// after the last drop on the bar grid — the same point the transition planner mixes out from.
    /// </summary>
    private List<CuePointEntity> BuildDropApproachCueSet(
        string trackHash, double bpm,
        double introTime,
        double drop1Time, float drop1Confidence,
        double drop2Time, float drop2Confidence,
        double outroTime, float outroConfidence,
        bool outroDetected, string? genre, double downbeatAnchor, double duration)
    {
        double beat = 60.0 / bpm, bar = 4 * beat;
        var bars = CountdownBars(genre, bpm);
        bool memoryCountdowns = CountdownsAsMemoryCues();
        int outBars = OutBarsAfterLastDrop(genre);
        var postBars = PostDropBars(genre);
        var cues = new List<CuePointEntity>(10);

        cues.Add(Make(trackHash, introTime, CuePointType.Intro, "Intro", 1.0f));

        void AddGroup(int number, double dropTime, float confidence, double notBefore)
        {
            foreach (var spec in DropCountdownCues.Layout(number, dropTime, bars, bpm, memoryCountdowns, postBars, duration))
            {
                if (spec.BarsBefore > 0 && spec.Timestamp <= notBefore) continue; // build-in would fall before the previous drop/intro
                var type = spec.IsDrop ? CuePointType.Drop : spec.BarsBefore > 0 ? CuePointType.Build : CuePointType.PhraseBoundary;
                var cue = Make(trackHash, spec.Timestamp, type, spec.Name, confidence);
                cue.SlotIndex = spec.SlotIndex;
                cue.Color = spec.Color;
                cues.Add(cue);
            }
        }
        AddGroup(1, drop1Time, drop1Confidence, introTime);

        // A second drop needs room for its own section: at least 16 bars after Drop 1 and 16 bars
        // before the end. A "drop" in the last bars is the outro (or a guess that ran past the end),
        // and used to be clamped to duration − 8 bars, putting [DROP 2] and its countdowns into the
        // outro (Flux Pavilion - Emotional (MUST DIE! Remix): Drop 2 at 3:50 of 4:03). Leave pads
        // D–F free instead; the DJ can still place Drop 2 by hand.
        bool hasDrop2 = drop2Time >= drop1Time + 16 * bar && (duration <= 0 || drop2Time <= duration - 16 * bar);
        if (hasDrop2) AddGroup(2, drop2Time, drop2Confidence, drop1Time);

        double lastDrop = hasDrop2 ? Math.Max(drop1Time, drop2Time) : drop1Time;
        bool detectedFits = outroDetected && outroTime > lastDrop + 8 * bar && (duration <= 0 || outroTime <= duration - 16 * bar);
        double? outTime = detectedFits
            ? outroTime
            : DropCountdownCues.OutTime(lastDrop, bpm, downbeatAnchor, duration, outBars)
              ?? (outroTime > lastDrop + 4 * bar ? outroTime : null); // never an [OUT] glued to the drop
        if (outTime is { } outAt)
        {
            var outCue = Make(trackHash, outAt, CuePointType.Outro, DropCountdownCues.OutName, detectedFits ? outroConfidence : Math.Min(outroConfidence, 0.8f));
            outCue.SlotIndex = DropCountdownCues.OutPad;
            outCue.Color = DropCountdownCues.OutColor;
            cues.Add(outCue);
        }

        cues.Sort((a, b) => a.TimestampInSeconds.CompareTo(b.TimestampInSeconds));
        return cues;
    }

    // ── DSP Path (sub-bass + spectral flux — no AI required) ──────────────

    /// <summary>
    /// Generates 8 structural cues directly from computed energy signals.
    ///
    /// Signal semantics used:
    ///   SubBassReturnTimestamps  → near-perfect drop markers (bass kicks back in)
    ///   SubBassDropoutTimestamps → near-perfect breakdown markers (bass drops out)
    ///   NoveltyDropSignatures    → (DropSeconds, BuildStartSeconds, Strength) — high-confidence boundaries
    ///   EnergyCurve              → 1s RMS windows for intro/outro shape
    /// </summary>
    private List<CuePointEntity> GenerateCuesDsp(
        string trackHash,
        AnalysisPipelineResult analysis,
        double downbeatAnchor,
        double duration,
        double bpm,
        IReadOnlyList<WaveformDrop> waveformDrops)
    {
        double bar = 60.0 / bpm * 4;

        // Genre-family-aware signal weighting — replaces the old single continuous-bassline
        // boolean with per-family weights from IGenreFamilyAnalysisStrategy. Breakbeat (DnB/Jungle)
        // leans on sub-bass; four-on-the-floor (House/Techno/Trance/EDM) leans on spectral flux,
        // since brickwall limiting washes out raw RMS for those genres. Unrecognized genres keep
        // today's old implicit non-continuous-bassline default (unchanged behavior).
        var classification = GenreFamilyClassifier.Classify(analysis.Genre, (float)bpm, analysis.GenreConfidence, analysis.GenreSource);
        if (classification.WasTempoOverride)
            _logger?.LogInformation("[GenreOverride] {Hash}: model genre '{Genre}' at {Bpm:F1} BPM overridden to Breakbeat",
                trackHash, analysis.Genre, bpm);
        IGenreFamilyAnalysisStrategy? strategy = classification.Family switch
        {
            GenreFamily.Breakbeat => (IGenreFamilyAnalysisStrategy?)_breakbeatStrategy,
            GenreFamily.FourOnTheFloor => _fourOnFloorStrategy,
            GenreFamily.Dubstep => _bassMusicStrategy,
            _ => null
        };
        // 0.85/0.45/1.0 — verified against git show 07834bc^ (the pre-genre-family default) so this
        // actually matches the "unchanged behavior for unrecognized genres" promise above.
        var weights = strategy?.GetSignalWeights() ?? new DropSignalWeights(0.85f, 0.45f, 1.0f);

        // ── 1. Collect and score drop candidates ──────────────────────────
        // Every signal votes, with its own reliability weight, and votes that land on the same
        // moment reinforce each other (MergeDropCandidates). Before this, all sub-bass returns
        // scored identically whenever the spectral-flux curve was unavailable — and the cached
        // fast path never persists that curve — so the *earliest* return in the selection window
        // won by accident. That is exactly how a 49s build hit beat the real 66s drop on
        // TR Tactics — Against The Grain, placing [DROP 1] 21s before the drop.
        var dropVotes = new List<DropCandidate>();

        foreach (var t in analysis.SubBassReturnTimestamps)
        {
            float fluxBonus = SampleFluxAt(analysis.SpectralFluxNovelty, t, duration);
            float score = weights.SubBassWeight * (0.7f + weights.SpectralFluxWeight * 0.3f * fluxBonus);
            dropVotes.Add(new DropCandidate(t, score + EnergyRiseBonus(analysis.EnergyCurve, t, duration), "sub-bass"));
        }

        foreach (var (dropTs, _, strength) in analysis.NoveltyDropSignatures)
            dropVotes.Add(new DropCandidate(dropTs, strength * 0.8f + EnergyRiseBonus(analysis.EnergyCurve, dropTs, duration), "novelty"));

        // Broadband RMS energy-jump candidates — catches genres where sub-bass never truly cuts
        // out (continuous-bassline techno/house), using the already-computed EnergyCurve. Every
        // genre gets a legitimate drop candidate this way, not just ones with a literal sub-bass
        // breakdown.
        foreach (var t in FindEnergyJumpCandidates(analysis.EnergyCurve, duration))
            dropVotes.Add(new DropCandidate(t, weights.EnergyJumpWeight * 0.75f, "energy"));

        // Family-specific drop candidates (e.g. FourOnTheFloor's structural-stripping return — the
        // moment the kick genuinely re-enters at full force after a real breakdown; Breakbeat's
        // novelty-corroborated sub-bass returns). They join the same vote pool instead of being
        // skipped when an unrelated candidate happens to sit nearby.
        if (strategy != null)
        {
            foreach (var (t, score) in strategy.GetFamilySpecificDropCandidates(analysis, bpm, downbeatAnchor))
                dropVotes.Add(new DropCandidate(t, score, "family"));
        }

        // The analysis' own reported first drop (the header's "Time till drop") is the strongest
        // single vote: it is already a consensus value, not one raw detector's output.
        if (analysis.HintedDropTimestamp is { } hinted && hinted > 0 && hinted < duration)
            dropVotes.Add(new DropCandidate(hinted, 0.95f, "hint"));

        var dropCandidates = MergeDropCandidates(dropVotes, bar);

        // ── 2. Pick primary drops (up to 2) ──────────────────────────────
        // Drop 1: the highest-scored candidate in 10-50% of the track. (Earlier/later windows were
        // measured: an earlier start helps Drop 1 but costs Drop 2 about as much.)
        var drop1 = dropCandidates
            .Where(d => d.Time < duration * 0.5 && d.Time > duration * 0.1)
            .OrderByDescending(d => d.Score).FirstOrDefault();
        // The bass returns in the waveform decide whenever there are any: they find twice as many real
        // drops as the votes above, in every genre. The votes then only fill in a missing Drop 2.
        if (waveformDrops.Count > 0) drop1 = (waveformDrops[0].Time, 1f);
        var drop2 = SelectSecondDrop(dropCandidates, drop1.Time > 0 ? drop1.Time : duration * 0.32,
            analysis.SubBassDropoutTimestamps, bar, duration);
        if (waveformDrops.Count > 1) drop2 = (waveformDrops[1].Time, 1f);

        // Fallback positions when signals are missing. Drops are the anchor every other cue in
        // this method is offset from, so a raw DSP timestamp is pulled onto the phrase grid — but
        // never by more than three quarters of a bar: the 8-bar grid is anchored on the detected
        // downbeat, and when that bar phase is wrong (a known failure mode of the strongest-beat
        // heuristic), an unbounded snap could drag a correctly detected drop over a bar away.
        double drop1Time = waveformDrops.Count > 0 ? drop1.Time // on a beat already
            : drop1.Time > 0 ? RefineFallbackDrop(analysis, duration, bpm, downbeatAnchor, SnapDropToGrid(drop1.Time, bpm, downbeatAnchor, analysis.BeatTimes))
            : SnapToPhrase(duration * 0.32, bpm, downbeatAnchor);
        double drop2Time = waveformDrops.Count > 1 ? drop2.Time
            : drop2.Time > 0 ? RefineFallbackDrop(analysis, duration, bpm, downbeatAnchor, SnapDropToGrid(drop2.Time, bpm, downbeatAnchor, analysis.BeatTimes))
            : SnapToPhrase(drop1Time + bar * 32, bpm, downbeatAnchor);

        // ── 3. Intro — first downbeat, adjusted for long DJ intros ────────
        // If energy is low for the first 8+ bars (a long low-level DJ-tool-style intro before the
        // track's real content starts), advance the intro cue past it to the first bar where
        // energy actually rises — otherwise Hot Cue A sits on near-silence instead of the true
        // start, forcing a DJ to nudge it manually every time. Previously this branch was a no-op
        // (both branches just reassigned introTime to the value it already had), so the "advance"
        // behavior described here never actually ran.
        double introTime = downbeatAnchor;
        if (analysis.EnergyCurve.Length > 0)
        {
            int barSamples = (int)Math.Round(bar); // 1s windows
            float earlyAvg = analysis.EnergyCurve.Take(barSamples * 8).DefaultIfEmpty(0).Average();
            float trackAvg = analysis.EnergyCurve.Average();
            if (earlyAvg < trackAvg * 0.5f)
            {
                double secPerSample = duration / analysis.EnergyCurve.Length;
                for (int i = 0; i < analysis.EnergyCurve.Length; i++)
                {
                    if (analysis.EnergyCurve[i] >= trackAvg * 0.5f)
                    {
                        double candidate = SnapToBar(i * secPerSample, bpm, downbeatAnchor);
                        introTime = Math.Max(downbeatAnchor, candidate);
                        break;
                    }
                }
            }
        }
        introTime = SLSKDONET.Services.AudioAnalysis.MusicStartIntroAnchor.Resolve(analysis.MusicStartSeconds, introTime, bpm);

        // ── 6. Outro — sustained energy drop-off near the end, else bar-math default ──
        double outroTime = SnapToPhrase(duration - bar * 8, bpm, downbeatAnchor);
        bool outroFound = false;
        if (analysis.EnergyCurve.Length > 8)
        {
            float trackPeak = analysis.EnergyCurve.Max();
            double secPerSample = duration / analysis.EnergyCurve.Length;
            for (int i = analysis.EnergyCurve.Length - 1; i > analysis.EnergyCurve.Length / 2; i--)
            {
                if (analysis.EnergyCurve[i] > trackPeak * 0.4f)
                {
                    double candidate = SnapToPhrase(i * secPerSample, bpm, downbeatAnchor);
                    if (candidate > drop2Time + bar * 4)
                    {
                        outroTime = candidate;
                        outroFound = true;
                    }
                    break;
                }
            }
        }

        return BuildDropApproachCueSet(
            trackHash, bpm, introTime,
            drop1Time, drop1.Time > 0 ? 0.93f : 0.70f,
            drop2Time, drop2.Time > 0 ? 0.90f : 0.65f,
            outroTime, outroFound ? 0.92f : 0.6f, outroFound, analysis.DropRuleGenre ?? analysis.Genre, downbeatAnchor, duration);
    }

    /// <summary>
    /// Drop 2 is the drop that follows Drop 1's breakdown: the best-scored candidate at least 16 bars
    /// after Drop 1, preferring candidates with a real sub-bass dropout (the breakdown valley) between
    /// Drop 1 and them. Previously it was simply the top score in the second half of the track, which
    /// ignored the stored dropouts entirely and failed when Drop 2 lands before the midpoint.
    /// Measured against Rekordbox's own phrase analysis (~590 EDM tracks, Tests/CueBenchmark
    /// --rekordbox-analysis): with the DSP path alone, Drop 2 within 4 bars +3 points and median error
    /// -2.9 s; no regression on Drop 1 or with phrase data present. Falls back to the old
    /// second-half pick when nothing qualifies.
    /// </summary>
    /// <summary>
    /// Phase B shadow: score the cues the live path just produced with the genre-aware consensus
    /// model and log the comparison. No cue timestamp is read from this result.
    /// </summary>
    private void ShadowScoreCues(
        string trackHash,
        AnalysisPipelineResult analysis,
        IReadOnlyList<CuePointEntity> cues,
        CueGenerationPath path)
    {
        if (_logger is null) return;

        var drops = cues
            .Where(c => c.Type == CuePointType.Drop)
            .OrderBy(c => c.TimestampInSeconds)
            .ToList();
        if (drops.Count < 2) return;

        var classification = GenreFamilyClassifier.Classify(analysis.Genre, analysis.Bpm, analysis.GenreConfidence, analysis.GenreSource);
        IGenreFamilyAnalysisStrategy? strategy = classification.Family switch
        {
            GenreFamily.Breakbeat => _breakbeatStrategy,
            GenreFamily.FourOnTheFloor => _fourOnFloorStrategy,
            GenreFamily.Dubstep => _bassMusicStrategy,
            _ => null,
        };
        if (strategy is null) return;

        double bar = 240.0 / analysis.Bpm;
        var candidates = drops
            .Select(c => (Time: c.TimestampInSeconds, Score: c.Confidence))
            .ToList();
        ShadowScoreDrop2(trackHash, analysis, candidates,
            drops[0].TimestampInSeconds, drops[^1].TimestampInSeconds, bar, classification, strategy, path);
    }

    private void ShadowScoreDrop2(
        string trackHash,
        AnalysisPipelineResult analysis,
        IReadOnlyList<(double Time, float Score)> candidates,
        double existingDrop1Time,
        double existingDrop2Time,
        double bar,
        GenreFamilyResult classification,
        IGenreFamilyAnalysisStrategy strategy,
        CueGenerationPath path)
    {
        var preset = strategy.ResolvePreset(classification.Subgenre);
        var scored = candidates
            .Select(c => BuildDropScoreCandidate(c, analysis, bar))
            .ToList();
        var result = DropConsensusScorer.RankAndSelectDrop2(
            scored, existingDrop1Time, analysis.DurationSeconds, analysis.Bpm, preset, strategy.ScoringWeights);

        if (result.Drop2 is null) return;
        bool agrees = Math.Abs(result.Drop2.TimeSeconds - existingDrop2Time) <= bar * 0.5;
        if (agrees)
        {
            _logger!.LogDebug(
                "[DropShadow] {Hash} path={Path} family={Family} existing={Existing:F2}s consensus={Consensus:F2}s agree=True score={Score:F3} preset={Preset}",
                trackHash, path, classification.Family, existingDrop2Time, result.Drop2.TimeSeconds,
                result.Drop2.FinalScore, preset.Genre);
            return;
        }

        _logger!.LogInformation(
            "[DropShadow] {Hash} path={Path} family={Family} existing={Existing:F2}s consensus={Consensus:F2}s agree=False score={Score:F3} preset={Preset}",
            trackHash, path, classification.Family, existingDrop2Time, result.Drop2.TimeSeconds,
            result.Drop2.FinalScore, preset.Genre);

        foreach (var c in result.Ranked.Take(4))
            _logger?.LogInformation(
                "[DropShadow] {Hash} candidate {Time:F2}s score={Score:F3} bars={Bars:F1} sub={Sub:F2} flux={Flux:F2} energy={Energy:F2} phrase={Phrase:F2} role={Role}",
                trackHash, c.TimeSeconds, c.FinalScore, c.SectionDurationBars,
                c.SubBassReturnStrength, c.SpectralFluxNovelty, c.SustainedPostEnergy,
                c.PhraseConfidence, c.InsideBuildOrBreakdown ? "build/break" : "drop");
    }

    private static DropScoreCandidate BuildDropScoreCandidate(
        (double Time, float Score) candidate, AnalysisPipelineResult analysis, double bar)
    {
        var at = FindPhraseAt(analysis.PhraseSegments, candidate.Time);
        var next = analysis.PhraseSegments
            .Where(s => s.Start > candidate.Time + 0.01)
            .OrderBy(s => s.Start)
            .FirstOrDefault();
        double end = next?.Start ?? analysis.DurationSeconds;
        double sectionBars = Math.Max(0, end - candidate.Time) / bar;

        var nearestDrop = analysis.PhraseSegments
            .Where(s => s.Label.StartsWith("Drop", StringComparison.OrdinalIgnoreCase))
            .OrderBy(s => Math.Abs(s.Start - candidate.Time))
            .FirstOrDefault();

        bool insideBuild = at is not null &&
            (at.Label.StartsWith("Build", StringComparison.OrdinalIgnoreCase) ||
             at.Label.StartsWith("Break", StringComparison.OrdinalIgnoreCase));

        double subBass = NormalizedAt(analysis.SubBassEnergyCurve, candidate.Time, analysis.DurationSeconds);
        if (subBass <= 0) subBass = Math.Clamp(candidate.Score, 0, 1);

        return new DropScoreCandidate
        {
            TimeSeconds = candidate.Time,
            SectionDurationBars = sectionBars,
            PhraseConfidence = nearestDrop?.Confidence ?? 0.35f,
            SubBassReturnStrength = subBass,
            SpectralFluxNovelty = NormalizedAt(analysis.SpectralFluxNovelty, candidate.Time, analysis.DurationSeconds),
            SustainedPostEnergy = SustainedEnergyAfter(analysis.EnergyCurve, candidate.Time, 8 * bar, analysis.DurationSeconds),
            InsideBuildOrBreakdown = insideBuild,
            // CUE-DETR is optional; null means the scorer redistributes its weight.
            CueDetrAgreement = null,
        };
    }

    private static PhraseSegment? FindPhraseAt(IReadOnlyList<PhraseSegment> phrases, double time)
        => phrases
            .Where(s => s.Start <= time + 0.01 && s.Start + s.Duration >= time - 0.01)
            .OrderByDescending(s => s.Start)
            .FirstOrDefault();

    private static double NormalizedAt(IReadOnlyList<float> curve, double time, double duration)
    {
        if (curve.Count == 0 || duration <= 0) return 0;
        double max = curve.Max();
        if (max <= 0) return 0;
        int index = (int)Math.Clamp(time / duration * (curve.Count - 1), 0, curve.Count - 1);
        return Math.Clamp(curve[index] / max, 0, 1);
    }

    private static double SustainedEnergyAfter(IReadOnlyList<float> curve, double time, double lengthSeconds, double duration)
    {
        if (curve.Count == 0 || duration <= 0) return 0;
        double max = curve.Max();
        if (max <= 0) return 0;
        double secondsPerSample = duration / curve.Count;
        int start = (int)Math.Clamp(time / secondsPerSample, 0, curve.Count - 1);
        int end = (int)Math.Clamp((time + lengthSeconds) / secondsPerSample, start + 1, curve.Count);
        double sum = 0;
        for (int i = start; i < end; i++) sum += curve[i];
        return Math.Clamp(sum / (end - start) / max, 0, 1);
    }

    internal static (double Time, float Score) SelectSecondDrop(
        IReadOnlyList<(double Time, float Score)> candidates, double drop1Time,
        IReadOnlyList<double> dropouts, double bar, double duration)
    {
        var eligible = candidates
            .Where(c => c.Time > drop1Time + bar * 16 && c.Time < duration * 0.92)
            .ToList();
        var afterBreakdown = eligible
            .Where(c => dropouts.Any(o => o > drop1Time + bar * 4 && o < c.Time - bar))
            .ToList();
        var pick = (afterBreakdown.Count > 0 ? afterBreakdown : eligible)
            .OrderByDescending(c => c.Score).FirstOrDefault();
        if (pick.Time > 0) return pick;

        return candidates
            .Where(c => c.Time >= duration * 0.5 && c.Time < duration * 0.9)
            .OrderByDescending(c => c.Score).FirstOrDefault();
    }

    /// <summary>
    /// Finds points in a broadband RMS energy curve (1s windows) where energy rises sharply
    /// and holds — not just a single spike — versus the level that preceded it. This is a
    /// candidate generator, not an authoritative drop decision: it feeds the same scored
    /// <c>dropCandidates</c> list as the sub-bass/novelty signals in <see cref="GenerateCuesDsp"/>.
    ///
    /// Requires the sustained level to also clear a fraction of the track's own mean energy, not
    /// just the preceding 4s — a purely local 1.6x jump fires on any loud-but-transient moment
    /// (a crash cymbal swell, a snare-roll fill) regardless of whether it's actually a drop.
    /// </summary>
    internal static List<double> FindEnergyJumpCandidates(float[] energyCurve, double duration)
    {
        var candidates = new List<double>();
        if (energyCurve.Length < 8 || duration <= 0) return candidates;

        float trackMeanEnergy = energyCurve.Average();

        double secPerSample = duration / energyCurve.Length;
        int precedingWindow = Math.Max(2, (int)Math.Round(4.0 / secPerSample));
        int sustainWindow = Math.Max(1, (int)Math.Round(2.0 / secPerSample));

        for (int i = precedingWindow; i < energyCurve.Length - sustainWindow; i++)
        {
            float precedingAvg = AverageRange(energyCurve, i - precedingWindow, i);
            if (precedingAvg <= 0f) continue;

            float sustainedAvg = AverageRange(energyCurve, i, i + sustainWindow);
            if (sustainedAvg > precedingAvg * 1.6f && sustainedAvg >= trackMeanEnergy * 0.9f)
            {
                candidates.Add(i * secPerSample);
                i += sustainWindow; // skip past this rise before looking for the next one
            }
        }

        return candidates;
    }

    private static float AverageRange(float[] data, int start, int endExclusive)
    {
        start = Math.Max(0, start);
        endExclusive = Math.Min(data.Length, endExclusive);
        if (endExclusive <= start) return 0f;
        float sum = 0f;
        for (int i = start; i < endExclusive; i++) sum += data[i];
        return sum / (endExclusive - start);
    }

    private static float SampleFluxAt(float[] fluxCurve, double timeSec, double duration)
    {
        if (fluxCurve.Length == 0 || duration <= 0) return 0f;
        int idx = (int)Math.Clamp(timeSec / duration * fluxCurve.Length, 0, fluxCurve.Length - 1);
        // sample a ±3 frame window and return normalized peak
        float peak = 0f;
        for (int i = Math.Max(0, idx - 3); i <= Math.Min(fluxCurve.Length - 1, idx + 3); i++)
            peak = Math.Max(peak, fluxCurve[i]);
        float max = fluxCurve.Max();
        return max > 0 ? peak / max : 0f;
    }

    // ── Heuristic Path (original logic, preserved) ──────────────────────────

    private List<CuePointEntity> GenerateCuesHeuristic(
        string trackHash,
        AnalysisPipelineResult analysis,
        double downbeatAnchor,
        double duration,
        double bpm,
        double? vocalStart,
        double? vocalEnd,
        double? vocalIntensity)
    {
        var cues = new List<CuePointEntity>();
        double beatDuration = 60.0 / bpm;
        double barDuration = beatDuration * 4;

        var rawCandidates = new HashSet<double>();

        foreach (var t in analysis.Transients)
        {
            double snapped = BeatGridService.SnapToBeatMultiple(t.Timestamp, bpm, 32, downbeatAnchor);
            if (vocalStart.HasValue && vocalEnd.HasValue && vocalIntensity.HasValue && vocalIntensity.Value > 0.4
                && snapped >= vocalStart.Value && snapped <= vocalEnd.Value)
            {
                double relativeToPhrase = (snapped - downbeatAnchor) / (beatDuration * 32);
                if (Math.Abs(relativeToPhrase - Math.Round(relativeToPhrase)) > 0.05)
                    snapped = BeatGridService.SnapToBeatMultiple(snapped, bpm, 32, downbeatAnchor);
            }
            rawCandidates.Add(snapped);
        }

        foreach (var r in analysis.SubBassReturnTimestamps)
            rawCandidates.Add(BeatGridService.SnapToBeatMultiple(r, bpm, 32, downbeatAnchor));

        foreach (var (dropTs, _, _) in analysis.NoveltyDropSignatures)
            rawCandidates.Add(BeatGridService.SnapToBeatMultiple(dropTs, bpm, 32, downbeatAnchor));

        var classified = _classifier.ClassifyAll(rawCandidates, duration, analysis);
        var candidates = classified
            .Select(c => (Time: c.Timestamp, Intent: c.Result.Intent, Confidence: c.Result.Confidence))
            .ToList();

        double downbeatTime = SLSKDONET.Services.AudioAnalysis.MusicStartIntroAnchor.Resolve(analysis.MusicStartSeconds, downbeatAnchor, bpm);
        cues.Add(Make(trackHash, downbeatTime, CuePointType.Intro, "First Downbeat", 1.0f));

        var mixInCand = candidates.FirstOrDefault(c => c.Intent == CueIntent.MixIn);
        double mixInTime = mixInCand.Time != 0 ? mixInCand.Time : downbeatAnchor + 32 * beatDuration;
        cues.Add(Make(trackHash, mixInTime, CuePointType.Intro, "Mix-In", mixInCand.Time != 0 ? mixInCand.Confidence : 0.7f));

        var drop1Cand = candidates.FirstOrDefault(c => c.Intent == CueIntent.FirstDrop);
        double drop1Time = drop1Cand.Time != 0 ? drop1Cand.Time : downbeatAnchor + 64 * beatDuration;
        cues.Add(Make(trackHash, drop1Time, CuePointType.Drop, "First Drop", drop1Cand.Time != 0 ? drop1Cand.Confidence : 0.7f));

        var brk1Cand = candidates.FirstOrDefault(c => c.Intent == CueIntent.FirstBreakdown && c.Time < drop1Time);
        double brk1Time = brk1Cand.Time != 0 ? brk1Cand.Time : drop1Time - 32 * beatDuration;
        if (brk1Time <= mixInTime) brk1Time = drop1Time - 16 * beatDuration;
        cues.Add(Make(trackHash, brk1Time, CuePointType.Breakdown, "First Breakdown", brk1Cand.Time != 0 ? brk1Cand.Confidence : 0.6f));

        var bridgeCand = candidates.FirstOrDefault(c => c.Intent == CueIntent.Bridge && c.Time > drop1Time);
        double bridgeTime = bridgeCand.Time != 0 ? bridgeCand.Time : drop1Time + 64 * beatDuration;
        cues.Add(Make(trackHash, bridgeTime, CuePointType.Breakdown, "Second Breakdown", bridgeCand.Time != 0 ? bridgeCand.Confidence : 0.6f));

        var drop2Cand = candidates.FirstOrDefault(c => c.Intent == CueIntent.FirstDrop && c.Time > bridgeTime);
        double drop2Time = drop2Cand.Time != 0 ? drop2Cand.Time : bridgeTime + 32 * beatDuration;
        cues.Add(Make(trackHash, drop2Time, CuePointType.Drop, "Second Drop", drop2Cand.Time != 0 ? drop2Cand.Confidence : 0.7f));

        var mixOutCand = candidates.LastOrDefault(c => c.Intent == CueIntent.MixOutWarning);
        double mixOutTime = mixOutCand.Time != 0 ? mixOutCand.Time : duration - 64 * beatDuration;
        if (mixOutTime <= drop2Time) mixOutTime = duration - 32 * beatDuration;
        cues.Add(Make(trackHash, mixOutTime, CuePointType.Outro, "Mix-Out Warning", mixOutCand.Time != 0 ? mixOutCand.Confidence : 0.7f));

        double finalBeatTime = duration - beatDuration;
        if (analysis.Transients.Count > 0)
        {
            var lastTransient = analysis.Transients.Last();
            if (duration - lastTransient.Timestamp < 10.0)
                finalBeatTime = lastTransient.Timestamp;
        }
        cues.Add(Make(trackHash, finalBeatTime, CuePointType.Outro, "Final Beat", 1.0f));

        cues.Sort((a, b) => a.TimestampInSeconds.CompareTo(b.TimestampInSeconds));
        return cues;
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static bool Is(PhraseSegment seg, string label) =>
        string.Equals(seg.Label, label, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Bars typically separating drop 1's section end from drop 2's start, by genre — used only
    /// as the last-resort arithmetic estimate when neither a second Drop phrase nor a Breakdown
    /// segment was found. Sourced from genre arrangement guides (KAN Samples DnB/dubstep guides,
    /// EDMProd, Mixed In Key, Myloops trance guide — not from this codebase's own empirical
    /// validation, since none of the real Rekordbox-cued tracks checked so far happened to exercise
    /// this exact fallback branch):
    ///   DnB/jungle:    mid-section 16-32 + breakdown 32 + rebuild 16  ≈ 72 bars
    ///   Dubstep/riddim: mid-section 16 + breakdown 32 + rebuild 16    ≈ 64 bars
    ///   House/techno:   single breakdown+buildup cycle to the next 32-bar mix point ≈ 32 bars
    ///   Trance:         breakdown 8-32 (avg ~20) + buildup 16         ≈ 36 bars
    /// Matched by substring against the free-text genre/subgenre string, case-insensitively, most
    /// specific first (so "liquid dnb" matches "dnb" and "tech house" matches "house" safely).
    /// Falls back to the DnB figure when genre is missing/unrecognized, since that's this library's
    /// dominant genre and the only one of these actually confirmed against real cue data (see the
    /// breakdown-anchored branch above, which this only backstops).
    /// </summary>
    private static double GetDrop2GapBars(string? genre)
    {
        if (string.IsNullOrWhiteSpace(genre)) return 72.0;
        string g = genre.ToLowerInvariant();

        if (g.Contains("drum") || g.Contains("dnb") || g.Contains("jungle") || g.Contains("neuro") || g.Contains("liquid"))
            return 72.0;
        if (g.Contains("dubstep") || g.Contains("riddim") || g.Contains("bass house") || g.Contains("brostep"))
            return 64.0;
        if (g.Contains("trance"))
            return 36.0;
        if (g.Contains("house") || g.Contains("techno") || g.Contains("edm") || g.Contains("electro"))
            return 32.0;

        return 72.0;
    }

    /// <summary>
    /// Strips StructuralAnalysisEngine's ordinal suffix ("Drop 1", "Build 2" → "Drop", "Build")
    /// down to the plain label vocabulary <see cref="Is"/> matches against. "Break" (an older/
    /// alternate short form seen in real persisted data) maps to "Breakdown"; unrecognized labels
    /// (Chorus/Verse/Bridge/Section) pass through unchanged — they're not consulted by cue
    /// placement, only Intro/Drop/Outro are, so there's nothing to normalize them into.
    /// </summary>
    private static string NormalizeLabel(string label)
    {
        if (string.Equals(label, "Break", StringComparison.OrdinalIgnoreCase)) return "Breakdown";

        int lastSpace = label.LastIndexOf(' ');
        if (lastSpace > 0 && int.TryParse(label.AsSpan(lastSpace + 1), out _))
            return label[..lastSpace];

        return label;
    }

    /// <summary>
    /// Cleans up a raw phrase-segment list before it drives cue placement. Handles three real,
    /// verified failure modes seen in phrase data from Rekordbox and StructuralAnalysisEngine:
    ///
    /// 0. Ordinal-suffixed labels ("Drop 1") — normalized to plain form by NormalizeLabel before
    ///    any of the below runs, so grouping/merging by label actually works.
    ///
    /// 1. A "restart": the segment timeline jumps backward by more than a few seconds partway
    ///    through the list — two separate structural interpretations concatenated into one list
    ///    (confirmed against real library data: 11/64 tracks sampled had this). Only the longest
    ///    contiguous run (by segment count) is kept; the shorter, discontinuous fragment is
    ///    dropped rather than left to interleave with the real timeline.
    ///
    /// 2. Rekordbox's phrase vocabulary uses "Chorus" (mapped to ORBIT's "Drop" label — see
    ///    RekordboxPssiService's mood-label tables) for each repeating 8/16-bar hook loop
    ///    individually, not once per structural drop — a single real drop section commonly shows
    ///    up as 3-4+ back-to-back "Drop" entries. 4x4 EDM/DnB structure has exactly two real drop
    ///    sections per track, not one per chorus repeat; taking the chronologically-first two raw
    ///    entries (the old behavior) picks two loops from the SAME drop instead of the two actual
    ///    drops. Consecutive same-label entries with no real gap between them are merged into one
    ///    logical section spanning the full run, so "the drop" means the whole run, not its first
    ///    8 bars — but capped at <see cref="MaxMergedClusterPhrases"/> phrases: verified case
    ///    (D'cypher - Dancing) had TWO real, separately-cued drops with zero gap between their
    ///    chorus repeats, so unbounded merging collapsed both into one ~155s/14-phrase blob and
    ///    lost the second drop to a pure bar-math guess. A real single drop section running longer
    ///    than that is rare enough that splitting it into two candidates (both still eligible for
    ///    the top-2-by-duration pick below) is the safer failure mode than never splitting at all.
    /// </summary>
    internal static List<PhraseSegment> SanitizeSegments(IReadOnlyList<PhraseSegment> segments, double bpm = 0)
    {
        if (segments.Count == 0) return new List<PhraseSegment>();

        const double MaxMergedClusterPhrases = 5.0;
        double maxClusterDuration = bpm > 0 ? MaxMergedClusterPhrases * (60.0 / bpm * 32) : double.MaxValue;

        // ── 0. Normalize labels: StructuralAnalysisEngine ("Heuristic" source) numbers its
        // sections ("Drop 1", "Drop 5", "Build 2") instead of using the plain "Drop"/"Build"/
        // "Intro"/"Outro" vocabulary Is() matches against — strip the ordinal so those segments
        // are actually recognized instead of silently falling through every Where(Is(...)) filter
        // below as unmatched noise.
        var normalized = segments.Select(s => new PhraseSegment
        {
            Label = NormalizeLabel(s.Label),
            Start = s.Start,
            Duration = s.Duration,
            Bars = s.Bars,
            Beats = s.Beats,
            Confidence = s.Confidence,
            Color = s.Color,
        }).ToList();

        var ordered = normalized.OrderBy(s => s.Start).ToList();

        // ── 1. Restart detection: split into contiguous-by-time runs, keep the longest ──
        // maxEndSoFar tracks progress WITHIN the current run only — it must reset when a new run
        // starts, or every segment after the first restart keeps comparing against the previous
        // run's (now-irrelevant) peak forever. Left unreset, a single early restart fragmented the
        // rest of the list into many tiny 1-2 item runs instead of one coherent second run — the
        // real bug behind D'cypher - Dancing picking a near-driveless 7-item run over the correct
        // one, collapsing its second drop into a pure bar-math guess.
        var runs = new List<List<PhraseSegment>> { new() { ordered[0] } };
        double maxEndSoFar = ordered[0].Start + ordered[0].Duration;
        const double RestartThresholdSeconds = 5.0;
        for (int i = 1; i < ordered.Count; i++)
        {
            var seg = ordered[i];
            if (seg.Start < maxEndSoFar - RestartThresholdSeconds)
            {
                runs.Add(new List<PhraseSegment>());
                maxEndSoFar = seg.Start + seg.Duration;
            }
            else
            {
                maxEndSoFar = Math.Max(maxEndSoFar, seg.Start + seg.Duration);
            }
            runs[^1].Add(seg);
        }
        var chosenRun = runs.OrderByDescending(r => r.Count).First();

        if (Environment.GetEnvironmentVariable("ORBIT_SANITIZE_DEBUG") == "1")
            Serilog.Log.Debug("[SanitizeSegments DEBUG] runs: [{Runs}] chosen size={ChosenSize}", string.Join(", ", runs.Select(r => r.Count)), chosenRun.Count);

        // ── 2. Merge consecutive same-label entries that are effectively back-to-back ──
        const double MergeGapToleranceSeconds = 2.0;
        var merged = new List<PhraseSegment>();
        foreach (var seg in chosenRun)
        {
            if (merged.Count > 0)
            {
                var last = merged[^1];
                double lastEnd = last.Start + last.Duration;
                double prospectiveEnd = Math.Max(lastEnd, seg.Start + seg.Duration);
                if (string.Equals(last.Label, seg.Label, StringComparison.OrdinalIgnoreCase) &&
                    seg.Start <= lastEnd + MergeGapToleranceSeconds &&
                    prospectiveEnd - last.Start <= maxClusterDuration)
                {
                    last.Duration = (float)(prospectiveEnd - last.Start);
                    last.Confidence = Math.Max(last.Confidence, seg.Confidence);
                    continue;
                }
            }
            merged.Add(new PhraseSegment
            {
                Label = seg.Label,
                Start = seg.Start,
                Duration = seg.Duration,
                Bars = seg.Bars,
                Beats = seg.Beats,
                Confidence = seg.Confidence,
                Color = seg.Color,
            });
        }

        if (Environment.GetEnvironmentVariable("ORBIT_SANITIZE_DEBUG") == "1")
        {
            Serilog.Log.Debug($"[SanitizeSegments DEBUG] bpm={bpm} maxClusterDuration={maxClusterDuration:F2} chosenRun.Count={chosenRun.Count} merged.Count={merged.Count}");
            foreach (var s in merged)
                Serilog.Log.Debug($"  {s.Label,-10} Start={s.Start,10:F2} Duration={s.Duration,8:F2} End={s.Start + s.Duration,10:F2}");
        }

        return merged;
    }

    private static double SnapToBar(double t, double bpm, double anchor)
    {
        double bar = 60.0 / bpm * 4;
        double offset = t - anchor;
        return anchor + Math.Round(offset / bar) * bar;
    }

    private static double RefineFallbackDrop(
        AnalysisPipelineResult analysis, double duration, double bpm, double downbeatAnchor, double snapped) =>
        analysis.Waveform is { Length: > 0 } && analysis.WaveformSampleCount > 0
            ? WaveformDropFinder.RefineDropTime(
                analysis.Waveform, analysis.WaveformSampleCount, duration, bpm, downbeatAnchor,
                snapped, analysis.BeatTimes, analysis.TrustBarPhase)
            : snapped;

    /// <summary>Nearest beat of the analysed grid. Beat phase is far more robust than bar phase
    /// (which relies on the strongest-beat downbeat guess), so a detected drop is cleaned up at beat
    /// resolution and the build-in cues are laid out by exact bar arithmetic from there.</summary>
    private static double SnapToBeat(double t, double bpm, double anchor, IReadOnlyList<double>? beatTimes = null)
    {
        double beat = 60.0 / bpm;
        if (beatTimes is { Count: >= 16 } && beatTimes[^1] > beatTimes[0])
        {
            int anchorIdx = NearestBeatIndex(beatTimes, anchor);
            if (Math.Abs(beatTimes[anchorIdx] - anchor) <= beat * 0.5)
                return Math.Max(0, beatTimes[NearestBeatIndex(beatTimes, t)]);
        }
        return Math.Max(0, anchor + Math.Round((t - anchor) / beat) * beat);
    }

    private static int NearestBeatIndex(IReadOnlyList<double> beats, double t)
    {
        int lo = 0, hi = beats.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (beats[mid] < t) lo = mid + 1; else hi = mid;
        }
        if (lo > 0 && Math.Abs(beats[lo - 1] - t) <= Math.Abs(beats[lo] - t))
            return lo - 1;
        return lo;
    }

    /// <summary>
    /// Cleans up a DSP-detected drop at beat resolution. It uses the 8-bar phrase line only when
    /// that line is already the nearest beat; otherwise it snaps to the nearest beat. A wider phrase
    /// snap dragged correctly detected drops up to a full bar off when the detected bar phase was
    /// wrong (66.0 s → 67.2 s, and 66.25 s → 67.25 s once sub-bass returns are compensated).
    /// </summary>
    private static double SnapDropToGrid(double t, double bpm, double anchor, IReadOnlyList<double>? beatTimes = null)
    {
        if (bpm <= 0) return t;
        double beat = 60.0 / bpm;
        double phrase = SnapToPhrase(t, bpm, anchor);
        return Math.Abs(phrase - t) <= 0.5 * beat ? phrase : SnapToBeat(t, bpm, anchor, beatTimes);
    }

    private readonly record struct DropCandidate(double Time, float Score, string Source);

    /// <summary>
    /// Merges nearby votes (within two bars) into one candidate whose score is the best single vote
    /// plus a corroboration bonus for every *other* signal that agrees. This is what turns several
    /// weak-but-agreeing detections into a winner over one louder false positive, and it makes the
    /// result independent of candidate ordering (the old code let the earliest of several tied
    /// sub-bass returns win).
    /// </summary>
    private static List<(double Time, float Score)> MergeDropCandidates(
        IReadOnlyList<DropCandidate> votes, double bar)
    {
        var result = new List<(double Time, float Score)>();
        var ordered = votes.Where(v => v.Time > 0).OrderBy(v => v.Time).ToList();
        double clusterWidth = bar * 2;

        int i = 0;
        while (i < ordered.Count)
        {
            var group = new List<DropCandidate> { ordered[i] };
            int j = i + 1;
            while (j < ordered.Count && ordered[j].Time - ordered[i].Time <= clusterWidth)
                group.Add(ordered[j++]);

            var strongest = group.OrderByDescending(g => g.Score).ThenBy(g => g.Time).First();
            float corroboration = group
                .Where(g => !string.Equals(g.Source, strongest.Source, StringComparison.Ordinal))
                .GroupBy(g => g.Source)
                .Sum(s => s.Max(g => g.Score));

            result.Add((strongest.Time, strongest.Score + 0.4f * corroboration));
            i = j;
        }
        return result;
    }

    /// <summary>
    /// Small score bonus (0–0.2) for a candidate sitting on a sustained broadband energy rise —
    /// the "the track actually lifts here" signal. Local-only, so a crash or fill that raises RMS
    /// for a second still needs another signal to agree before it can outrank a real drop.
    /// </summary>
    private static float EnergyRiseBonus(float[] curve, double time, double duration)
    {
        if (curve.Length < 8 || duration <= 0) return 0f;
        double secPerSample = duration / curve.Length;
        int idx = (int)Math.Clamp(time / secPerSample, 0, curve.Length - 1);
        int before = Math.Max(2, (int)Math.Round(4.0 / secPerSample));
        int after = Math.Max(1, (int)Math.Round(2.0 / secPerSample));
        float pre = AverageRange(curve, idx - before, idx);
        float post = AverageRange(curve, idx, idx + after);
        if (pre <= 0f) return 0f;
        return 0.2f * Math.Clamp((post / pre - 1f) / 1.5f, 0f, 1f);
    }

    /// <summary>Standard EDM/house/techno phrase length in bars. A DJ placing cues in Rekordbox
    /// places them where the phrase lands, not mid-phrase, so structural cues (drops, breakdowns,
    /// builds) should snap to this grid rather than the finer single-bar grid <see cref="SnapToBar"/>
    /// gives. Matches the 32-beat (8-bar) phrase length <see cref="GenerateCuesHeuristic"/> already
    /// assumes via <see cref="Timeline.BeatGridService.SnapToBeatMultiple"/>, and the bar*8/*16/*32
    /// offsets used as fallback spacing throughout this file.</summary>
    private const int PhraseLengthBars = 8;

    private static double SnapToPhrase(double t, double bpm, double anchor) =>
        BeatGridService.SnapToBeatMultiple(t, bpm, PhraseLengthBars * 4, anchor);

    private static CuePointEntity Make(string trackHash, double ts, CuePointType type, string label, float confidence)
    {
        string color = type switch
        {
            CuePointType.Intro          => "#00FFFF",
            CuePointType.Outro          => "#00FFFF",
            CuePointType.Drop           => "#FF0000",
            CuePointType.Breakdown      => "#800080",
            CuePointType.Build          => "#FFFF00",
            CuePointType.PhraseBoundary => "#0000FF",
            _                           => "#FFFFFF",
        };
        return new CuePointEntity
        {
            Id = Guid.NewGuid(),
            TrackUniqueHash = trackHash,
            TimestampInSeconds = Math.Max(0.0, ts),
            Type = type,
            Label = label,
            Color = color,
            IsAutoGenerated = true,
            Confidence = Math.Clamp(confidence, 0f, 1f),
            CreatedAt = DateTime.UtcNow,
        };
    }
}
