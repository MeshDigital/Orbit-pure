using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SLSKDONET.Data.Entities;
using SLSKDONET.Engine.Transitions;

namespace SLSKDONET.Services.Transitions;

/// <summary>
/// Loads what <see cref="TransitionPlanner"/> needs from the library (analysis + cues) and plans
/// a transition for a track pair. Used by real playback (PlayerViewModel's Auto transitions) and
/// the Mix editor, so both agree on where and how a pair mixes.
/// </summary>
public sealed class TransitionPlanService
{
    /// <summary>Auto-detected Drop 2 cues below this confidence (e.g. 0.50 arithmetic guesses) are not trusted for Drop Handover/Sync.</summary>
    public const float MinTrustedAutoDrop2Confidence = 0.70f;

    private readonly DatabaseService _database;
    private readonly ICuePointService _cues;
    private readonly SLSKDONET.Configuration.AppConfig? _config;
    private readonly AsyncLocal<Dictionary<string, TrackStructure?>> _structureScope = new();

    public TransitionPlanService(DatabaseService database, ICuePointService cues, SLSKDONET.Configuration.AppConfig? config = null)
    {
        _database = database;
        _cues = cues;
        _config = config;
    }

    /// <summary>Structure of a track, or null when it hasn't been analysed.</summary>
    public async Task<TrackStructure?> LoadStructureAsync(string trackHash)
    {
        if (string.IsNullOrWhiteSpace(trackHash)) return null;
        var scope = _structureScope.Value;
        if (scope != null && scope.TryGetValue(trackHash, out var cached)) return cached;

        var structure = await LoadStructureCoreAsync(trackHash).ConfigureAwait(false);
        if (scope != null) scope[trackHash] = structure;
        return structure;
    }

    private async Task<TrackStructure?> LoadStructureCoreAsync(string trackHash)
    {
        var features = await _database.GetAudioFeaturesByHashAsync(trackHash).ConfigureAwait(false);
        if (features == null || features.Bpm <= 0 || features.TrackDuration < MinPlausibleDuration) return null;
        var cues = await _cues.GetByTrackIdAsync(trackHash).ConfigureAwait(false);
        // Broken analysis (seen: a 4-minute track stored as 3 s) would plan a mix-out at the start.
        if (cues.Any(c => c.TimestampInSeconds > features.TrackDuration + 5)) return null;
        var (lines, sings) = await LoadLyricsAsync(trackHash).ConfigureAwait(false);
        return BuildStructure(features, cues) with { LyricLines = lines, SingsSomewhere = sings };
    }

    /// <summary>What the lyrics already stored for this track say (never looks them up online): the sung lines when
    /// they are timed, else whether there is enough text to know that somebody sings.</summary>
    private async Task<(IReadOnlyList<SLSKDONET.Engine.Analysis.VocalSection>? Lines, bool SingsSomewhere)> LoadLyricsAsync(string trackHash)
    {
        try
        {
            var (lrc, plain) = await _database.GetStoredLyricsAsync(trackHash).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(lrc))
            {
                var lines = SLSKDONET.Engine.Analysis.LyricTiming.SungLines(
                    Lyrics.LrclibLyricsService.ParseLrc(lrc).Select(l => (l.Seconds, l.Text)));
                if (lines.Count > 0) return (lines, false);
            }
            return (null, SLSKDONET.Engine.Analysis.LyricTiming.HasSungText(plain));
        }
        catch (Exception ex)
        {
            // Lyrics only refine the plan; without them it is the plan ORBIT always made.
            Serilog.Log.Warning(ex, "[Mix] Couldn't read the stored lyrics of {Hash}; planning without them", trackHash);
            return (null, false);
        }
    }

    /// <summary>
    /// Shares track structures between the pair plans made inside the returned scope. Connector
    /// planning visits every neighbouring pair, so without this each interior track's full analysis
    /// row (including waveform/embedding blobs) is read twice. The scope is async-local and
    /// single-caller; nothing is cached beyond it.
    /// </summary>
    public IDisposable BeginStructureScope()
    {
        var previous = _structureScope.Value;
        _structureScope.Value = new Dictionary<string, TrackStructure?>(StringComparer.Ordinal);
        return new StructureScope(this, previous);
    }

    private sealed class StructureScope(TransitionPlanService owner, Dictionary<string, TrackStructure?>? previous) : IDisposable
    {
        public void Dispose() => owner._structureScope.Value = previous!;
    }

    /// <summary>Plans (outgoing → incoming); null when either track lacks analysis.</summary>
    public async Task<(TransitionPlan Plan, TrackStructure Outgoing, TrackStructure Incoming)?> PlanAsync(
        string outgoingHash, string incomingHash, double compatibility)
    {
        var outgoing = await LoadStructureAsync(outgoingHash).ConfigureAwait(false);
        var incoming = await LoadStructureAsync(incomingHash).ConfigureAwait(false);
        if (outgoing == null || incoming == null) return null;
        return (TransitionPlanner.Plan(outgoing, incoming, compatibility, allowDoubleDrop: _config?.AutoMixAllowDoubleDrop ?? false), outgoing, incoming);
    }

    /// <summary>Public for tests.</summary>
    public static TrackStructure BuildStructure(AudioFeaturesEntity f, IReadOnlyList<CuePointEntity> cues)
    {
        // Countdown/approach markers are Build-type, so Drop-type cues are the drops themselves.
        var ordered = cues.Where(c => !c.IsLoop).OrderBy(c => c.TimestampInSeconds).ToList();
        var drops = DistinctDropCues(ordered.Where(c => c.Type == CuePointType.Drop).ToList(), f.Bpm);
        bool isDrop2Trusted = drops.Count > 1 && (!drops[1].IsAutoGenerated || drops[1].Confidence >= MinTrustedAutoDrop2Confidence);
        // Rekordbox's grid stays as Rekordbox made it (in an MP3 it is often 11-16 ms beside the hits), but a mix must put
        // the hits together. A grid the user set is taken at its word.
        bool userGrid = SLSKDONET.Services.AudioAnalysis.GridWriteRules.IsUserOwned(f);
        double toHits = userGrid ? 0 : (f.GridHitMs ?? 0) / 1000;
        var beats = SLSKDONET.Services.AudioAnalysis.BeatGridFitter.ParseTicks(f.BeatGridJson);
        double downbeat = Math.Max(0, f.DownbeatOffsetSeconds);
        if (toHits != 0)
        {
            for (int i = 0; i < beats.Length; i++) beats[i] += toHits;
            downbeat += toHits;
            if (downbeat < 0 && f.Bpm > 0) downbeat += 240.0 / f.Bpm; // the first bar line fell off the start
        }
        return new TrackStructure
        {
            DurationSeconds = f.TrackDuration,
            Bpm = f.Bpm,
            FirstDownbeat = downbeat,
            IntroCue = ordered.FirstOrDefault(c => c.Type == CuePointType.Intro)?.TimestampInSeconds,
            Drop1 = drops.Count > 0 ? drops[0].TimestampInSeconds : null,
            Drop2 = drops.Count > 1 ? drops[1].TimestampInSeconds : null,
            IsDrop2Trusted = isDrop2Trusted,
            OutroCue = ordered.LastOrDefault(c => c.Type == CuePointType.Outro)?.TimestampInSeconds,
            LastSound = LastSoundSeconds(f.EnergyCurveJson, f.TrackDuration),
            VocalStart = f.VocalStartSeconds,
            VocalEnd = f.VocalEndSeconds,
            VocalSections = SLSKDONET.Engine.Analysis.VocalActivity.ParseSections(f.VocalSectionsJson),
            Energy = Math.Clamp(f.Energy, 0, 1),
            IntroEndMarker = ordered.FirstOrDefault(c => c.Type == CuePointType.IntroEnd)?.TimestampInSeconds,
            OutroStartMarker = ordered.LastOrDefault(c => c.Type == CuePointType.OutroStart)?.TimestampInSeconds,
            MixInMarker = ordered.FirstOrDefault(c => c.Type == CuePointType.MixIn)?.TimestampInSeconds,
            MixOutMarker = ordered.LastOrDefault(c => c.Type == CuePointType.MixOut)?.TimestampInSeconds,
            BeatGrid = beats,
            HitsHeard = userGrid || f.GridHitMs is not null,
            GridDoubtful = f.GridSource != SLSKDONET.Services.AudioAnalysis.GridWriteRules.SourceUser
                && SLSKDONET.Services.AudioAnalysis.GridReviewQuery.NeedsReview(f.GridVerified, f.GridConfidence),
            Drop1Countdowns = drops.Count > 0 ? CountdownsBefore(ordered, drops[0].TimestampInSeconds, f.Bpm) : Array.Empty<int>(),
            Drop2Countdowns = drops.Count > 1 ? CountdownsBefore(ordered, drops[1].TimestampInSeconds, f.Bpm) : Array.Empty<int>(),
        };
    }

    /// <summary>Bars of the countdown cues ("[IN -32]", "[IN2 -16]") that really sit that many bars
    /// before <paramref name="drop"/> (within one bar) — the label alone could belong to the other drop.</summary>
    public static IReadOnlyCollection<int> CountdownsBefore(IReadOnlyList<CuePointEntity> cues, double drop, double bpm)
    {
        double bar = 240.0 / (bpm > 0 ? bpm : 174.0);
        var bars = new SortedSet<int>();
        foreach (var c in cues)
        {
            if (c.Type != CuePointType.Build) continue;
            if (SLSKDONET.Engine.Cueing.DropCountdownCues.CountdownBars(c.Label) is not int n || n <= 0) continue;
            if (Math.Abs(c.TimestampInSeconds - (drop - n * bar)) <= bar) bars.Add(n);
        }
        return bars;
    }

    /// <summary>Tracks shorter than this are treated as unanalysed (corrupt durations).</summary>
    public const double MinPlausibleDuration = 30;

    /// <summary>
    /// The real drops, in time order: your own Drop cues first, then auto ones that aren't within 16
    /// bars of a drop already taken — a hand-set "Drop 1" next to an auto "[DROP 1] ✓AI" two seconds
    /// later is one drop, not Drop 1 and Drop 2 (which made Drop Sync mix out a minute early).
    /// </summary>
    public static List<CuePointEntity> DistinctDropCues(IReadOnlyList<CuePointEntity> dropCues, double bpm)
    {
        double minGap = 16 * 240.0 / (bpm > 0 ? bpm : 174);
        var taken = new List<CuePointEntity>();
        foreach (var cue in dropCues.OrderBy(c => c.IsAutoGenerated).ThenBy(c => c.TimestampInSeconds))
            if (taken.All(t => Math.Abs(t.TimestampInSeconds - cue.TimestampInSeconds) >= minGap))
                taken.Add(cue);
        taken.Sort((a, b) => a.TimestampInSeconds.CompareTo(b.TimestampInSeconds));
        return taken;
    }

    public static List<double> DistinctDrops(IReadOnlyList<CuePointEntity> dropCues, double bpm) =>
        DistinctDropCues(dropCues, bpm).Select(c => c.TimestampInSeconds).ToList();

    /// <summary>
    /// Last second the track is audible, from the stored 1-per-second energy curve (normalised to
    /// its loudest second): the end of the last second above 5 % of peak. Mixxx does the same with
    /// a -60 dBFS threshold to find "outro end".
    /// </summary>
    public static double? LastSoundSeconds(string? energyCurveJson, double duration)
    {
        if (string.IsNullOrWhiteSpace(energyCurveJson) || energyCurveJson == "[]") return null;
        try
        {
            var curve = JsonSerializer.Deserialize<float[]>(energyCurveJson);
            if (curve is not { Length: > 4 }) return null;
            float peak = curve.Max();
            if (peak <= 0) return null;
            for (int i = curve.Length - 1; i >= 0; i--)
                if (curve[i] > peak * 0.05f)
                    return Math.Min(duration, i + 1.0);
        }
        catch (JsonException ex)
        {
            if (System.Threading.Interlocked.Exchange(ref _loggedMalformedCurveJson, 1) == 0)
                Serilog.Log.Debug(ex, "TransitionPlanService ignored malformed energy curve JSON");
        }
        return null;
    }
    private static int _loggedMalformedCurveJson;
}
