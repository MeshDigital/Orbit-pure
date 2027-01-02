using System;
using System.Collections.Generic;
using System.Linq;
using SLSKDONET.Models.EditLab;
using SLSKDONET.Utils;

namespace SLSKDONET.Services.EditLab;

/// <summary>A place to start or enter a track: a phrase from its analysis, in whole bars from its downbeat.</summary>
public sealed record BlendPoint(string Label, double Bar)
{
    public override string ToString() => Label;
}

/// <summary>
/// Turns <see cref="BlendSettings"/> into ordinary lanes and clips: all of track A up to the blend,
/// each layer's two halves during it, then the rest of track B. Everything can still be edited by
/// hand afterwards. Positions don't depend on the project tempo, so changing it keeps the blend valid.
/// </summary>
public static class BlendLayout
{
    /// <summary>Both the full mix and its separate layers play this long around the blend's edges, so the hand-over can't click.</summary>
    public const double SeamBars = 1.0 / 16;
    /// <summary>The fade of a "clean cut" (about 7 ms). It ends on the beat, so the first hit is untouched.</summary>
    public const double CutBars = 1.0 / 256;
    /// <summary>Bars of plain track on either side of the blend in the preview loop.</summary>
    public const int ContextBars = 4;
    public const int MinBars = 1, MaxBars = 128;

    /// <summary>Why these tracks can't be blended, or null.</summary>
    public static string? Blocker(EditSource? a, EditSource? b)
    {
        if (a == null || b == null) return "Add two tracks, then pick which one plays first.";
        if (a.TrackHash == b.TrackHash) return "Pick two different tracks.";
        foreach (var s in new[] { a, b })
        {
            if (s.Bpm <= 0) return $"\"{s.Title}\" has no BPM yet. Analyse it in the Library first, so the beats can line up.";
            if (s.DurationSeconds <= 0) return $"The length of \"{s.Title}\" isn't known. Analyse it in the Library first.";
        }
        return null;
    }

    private static ClipMatch Match(EditProject project, EditSource source) =>
        EditMatching.Resolve(project, new EditClip { SourceHash = source.TrackHash, TempoMode = ClipTempoMode.Follow }, source);

    /// <summary>Seconds of the source file that fill one timeline bar.</summary>
    public static double SourceSecondsPerBar(EditProject project, EditSource source) =>
        EditMatching.SecondsPerBar(project) * Match(project, source).Speed;

    /// <summary>Timeline bars from the source's downbeat to its end.</summary>
    public static double BarsInSource(EditProject project, EditSource source) =>
        Math.Max(0, (source.DurationSeconds - source.DownbeatSeconds) / SourceSecondsPerBar(project, source));

    /// <summary>The source's phrases as whole bars, in order.</summary>
    private static List<(string Label, int Bar)> Phrases(EditProject project, EditSource source)
    {
        double spb = SourceSecondsPerBar(project, source);
        double end = BarsInSource(project, source);
        return source.Phrases.OrderBy(p => p.StartSeconds)
            .Select(p => (Label: string.IsNullOrWhiteSpace(p.Label) ? "Phrase" : p.Label.Trim(), Bar: (int)Math.Round((p.StartSeconds - source.DownbeatSeconds) / spb)))
            .Where(p => p.Bar >= 0 && p.Bar < end)
            .DistinctBy(p => p.Bar)
            .ToList();
    }

    private static bool Is(string label, string kind) => label.Contains(kind, StringComparison.OrdinalIgnoreCase);

    private static BlendPoint Point(EditProject project, EditSource source, string label, int bar) =>
        new($"{label} · bar {bar + 1} · {NumFormat.Duration(source.DownbeatSeconds + bar * SourceSecondsPerBar(project, source))}", bar);

    /// <summary>Where track A can start handing over.</summary>
    public static IReadOnlyList<BlendPoint> OutPoints(EditProject project, EditSource a) =>
        Phrases(project, a).Where(p => p.Bar > 0).Select(p => Point(project, a, p.Label, p.Bar)).ToList();

    /// <summary>Where track B can come in, including run-ups that land its drops on the end of the blend.</summary>
    public static IReadOnlyList<BlendPoint> InPoints(EditProject project, EditSource b, int lengthBars)
    {
        var phrases = Phrases(project, b);
        var points = new List<BlendPoint>();
        foreach (var drop in phrases.Where(p => Is(p.Label, "drop") && p.Bar >= lengthBars))
            points.Add(Point(project, b, $"So \"{drop.Label}\" lands at the end", drop.Bar - lengthBars));
        if (phrases.All(p => p.Bar != 0)) points.Add(Point(project, b, "First beat", 0));
        points.AddRange(phrases.Select(p => Point(project, b, p.Label, p.Bar)));
        return points;
    }

    /// <summary>A first blend for these two tracks: out at A's outro, in so that B's first drop lands as the blend ends.</summary>
    public static BlendSettings Suggest(EditProject project, EditSource a, EditSource b)
    {
        double barsA = BarsInSource(project, a), barsB = BarsInSource(project, b);
        var phrasesA = Phrases(project, a);

        int length = new[] { 16, 8, 4, 2 }.FirstOrDefault(n => n * 2 <= Math.Min(barsA, barsB), 1);
        bool Fits((string Label, int Bar) p) => p.Bar > 0 && barsA - p.Bar >= length;
        var outro = phrasesA.LastOrDefault(p => Is(p.Label, "outro") && Fits(p));
        var last = phrasesA.LastOrDefault(Fits);
        double outBar = outro.Label != null ? outro.Bar
            : last.Label != null && last.Bar >= barsA / 2 ? last.Bar
            : Math.Max(0, Math.Floor((barsA - length) / 8) * 8);

        // A long outro over a long intro has room for a longer blend.
        var drop = Phrases(project, b).FirstOrDefault(p => Is(p.Label, "drop") && p.Bar >= length);
        if (length == 16 && barsA - outBar >= 32 && drop.Label != null && drop.Bar >= 32) length = 32;

        var recipe = BlendRecipe.BuiltIn[0];
        return new BlendSettings
        {
            TrackA = a.TrackHash,
            TrackB = b.TrackHash,
            OutBar = outBar,
            InBar = drop.Label != null ? drop.Bar - length : 0,
            LengthBars = length,
            UseStems = EditLabSourceService.HasAllStems(a) && EditLabSourceService.HasAllStems(b),
            RecipeName = recipe.Name,
            Moves = BlendRecipe.CompleteMoves(recipe.Moves),
        };
    }

    /// <summary>The gain that brings B to A's loudness; 0 when either isn't measured.</summary>
    public static double LevelMatchDb(EditSource a, EditSource b) =>
        a.LoudnessLufs is { } la && b.LoudnessLufs is { } lb ? Math.Round(Math.Clamp(la - lb, -12, 6), 1) : 0;

    /// <summary>The project bar at which the blend starts. Track A starts on a whole bar early enough to keep what comes before its downbeat.</summary>
    public static double StartBar(EditProject project, BlendSettings blend)
    {
        var a = project.FindSource(blend.TrackA);
        return a == null ? 0 : Math.Max(0, blend.OutBar) + LeadBars(project, a);
    }

    private static double LeadBars(EditProject project, EditSource a) =>
        a.DownbeatSeconds > 0.05 ? Math.Ceiling(a.DownbeatSeconds / SourceSecondsPerBar(project, a) - 1e-6) : 0;

    /// <summary>Lays <see cref="EditProject.Blend"/> out, replacing every lane. Lanes that were muted or soloed stay so.
    /// <paramref name="setLoop"/> puts the loop around the blend; without it a loop the user drew is kept.</summary>
    public static void Apply(EditProject project, bool setLoop = true)
    {
        var blend = project.Blend ?? throw new InvalidOperationException("There is no blend to lay out.");
        var a = project.FindSource(blend.TrackA);
        var b = project.FindSource(blend.TrackB);
        if (Blocker(a, b) is { } blocker) throw new InvalidOperationException(blocker);
        Normalize(project, blend, a!, b!);

        var previous = project.Lanes.GroupBy(l => l.Name).ToDictionary(g => g.Key, g => g.First());
        project.Lanes = Build(project, blend, a!, b!);
        foreach (var lane in project.Lanes)
        {
            if (!previous.TryGetValue(lane.Name, out var old)) continue;
            (lane.Id, lane.Muted, lane.Solo) = (old.Id, old.Muted, old.Solo);
        }
        project.Limiter = true;
        if (!setLoop && project.HasLoopRegion) return;
        double start = StartBar(project, blend);
        project.LoopStartBar = Math.Max(0, start - ContextBars);
        project.LoopEndBar = start + blend.LengthBars + ContextBars;
    }

    /// <summary>Keeps the blend inside both tracks.</summary>
    private static void Normalize(EditProject project, BlendSettings blend, EditSource a, EditSource b)
    {
        double barsA = BarsInSource(project, a), barsB = BarsInSource(project, b);
        int longest = Math.Max(MinBars, (int)Math.Floor(Math.Min(barsA, barsB)));
        blend.LengthBars = Math.Clamp(blend.LengthBars, MinBars, Math.Min(MaxBars, longest));
        blend.OutBar = Math.Clamp(blend.OutBar, 0, Math.Max(0, Math.Floor(barsA - blend.LengthBars)));
        blend.InBar = Math.Clamp(blend.InBar, 0, Math.Max(0, Math.Floor(barsB - blend.LengthBars)));
        blend.NudgeMs = Math.Clamp(blend.NudgeMs, -500, 500);
        blend.Moves = BlendRecipe.CompleteMoves(blend.Moves);
    }

    /// <summary>True when the arrangement still is what the blend lays out, so it can be laid out again without losing handwork.</summary>
    public static bool Matches(EditProject project)
    {
        if (project.Blend is not { } blend || project.FindSource(blend.TrackA) is not { } a || project.FindSource(blend.TrackB) is not { } b) return false;
        if (Blocker(a, b) != null) return false;
        var wanted = Build(project, blend, a, b);
        if (wanted.Count != project.Lanes.Count) return false;
        return wanted.Zip(project.Lanes).All(pair => pair.First.Clips.Count == pair.Second.Clips.Count
            && pair.First.Clips.Zip(pair.Second.Clips).All(c => Same(c.First, c.Second)));
    }

    private static bool Same(EditClip x, EditClip y)
    {
        static bool Near(double p, double q) => Math.Abs(p - q) < 1e-6;
        return x.SourceHash == y.SourceHash && x.Stem == y.Stem && x.Band == y.Band && x.KeyLock == y.KeyLock
            && x.TempoMode == y.TempoMode && x.KeyMode == y.KeyMode && x.ManualSemitones == y.ManualSemitones
            && x.FadeInCurve == y.FadeInCurve && x.FadeOutCurve == y.FadeOutCurve
            && Near(x.SourceInSeconds, y.SourceInSeconds) && Near(x.StartBar, y.StartBar) && Near(x.LengthBars, y.LengthBars)
            && Near(x.GainDb, y.GainDb) && Near(x.FadeInBars, y.FadeInBars) && Near(x.FadeOutBars, y.FadeOutBars);
    }

    private static List<EditLane> Build(EditProject project, BlendSettings blend, EditSource a, EditSource b)
    {
        double start = StartBar(project, blend);
        double length = blend.LengthBars;
        double end = start + length;
        double secondsPerBarA = SourceSecondsPerBar(project, a), secondsPerBarB = SourceSecondsPerBar(project, b);
        double outSeconds = a.DownbeatSeconds + blend.OutBar * secondsPerBarA;
        // Nudging B later means it is that much less far into itself at any moment (B's own time, so the tempo doesn't matter).
        double inSeconds = b.DownbeatSeconds + blend.InBar * secondsPerBarB - blend.NudgeMs / 1000;
        double gainB = blend.MatchLevel ? LevelMatchDb(a, b) : 0;

        EditClip Clip(EditSource source, double from, double to) => new()
        {
            SourceHash = source.TrackHash,
            StartBar = from,
            LengthBars = to - from,
            SourceInSeconds = source == a ? outSeconds + (from - start) * secondsPerBarA : inSeconds + (from - start) * secondsPerBarB,
            GainDb = source == a ? 0 : gainB,
            KeyLock = blend.KeyLock,
            TempoMode = ClipTempoMode.Follow,
        };

        bool hasBody = start > SeamBars;
        double layersFrom = hasBody ? start - SeamBars : start;
        var bodyA = new EditLane { Name = $"A · {EditProjectEditor.ShortName(a)}" };
        if (hasBody)
        {
            var clip = Clip(a, 0, start);
            (clip.FadeOutBars, clip.FadeOutCurve) = (SeamBars, FadeCurve.Seam);
            bodyA.Clips.Add(clip);
        }
        var bodyB = new EditLane { Name = $"B · {EditProjectEditor.ShortName(b)}" };
        {
            double remaining = (b.DurationSeconds - inSeconds) / secondsPerBarB - length;
            if (remaining > SeamBars)
            {
                var clip = Clip(b, end, end + remaining);
                (clip.FadeInBars, clip.FadeInCurve) = (SeamBars, FadeCurve.Seam);
                bodyB.Clips.Add(clip);
            }
        }

        var layersA = new List<EditLane>();
        var layersB = new List<EditLane>();
        foreach (var layer in blend.UseStems ? BlendRecipe.StemLayers : BlendRecipe.BandLayers)
        {
            var move = blend.Moves[layer];
            string label = LayerLabel(layer).ToLowerInvariant();

            void Configure(EditClip clip)
            {
                if (!blend.UseStems) clip.Band = layer == BlendLayer.Bass ? EditBand.Low : EditBand.High;
                else clip.Stem = layer switch
                {
                    BlendLayer.Vocals => EditStem.Vocals,
                    BlendLayer.Drums => EditStem.Drums,
                    BlendLayer.Bass => EditStem.Bass,
                    _ => EditStem.Other,
                };
            }

            var laneA = new EditLane { Name = $"A {label}" };
            double outEnd = start + move.OutTo * length;
            if (outEnd > layersFrom)
            {
                var clip = Clip(a, layersFrom, outEnd);
                Configure(clip);
                if (hasBody) (clip.FadeInBars, clip.FadeInCurve) = (SeamBars, FadeCurve.Seam);
                clip.FadeOutBars = Math.Min(clip.LengthBars, Math.Max(CutBars, (move.OutTo - move.OutFrom) * length));
                clip.FadeOutCurve = FadeCurve.EqualPower;
                laneA.Clips.Add(clip);
            }
            layersA.Add(laneA);

            var laneB = new EditLane { Name = $"B {label}" };
            {
                double rise = (move.InTo - move.InFrom) * length;
                double from = start + move.InFrom * length;
                if (rise < CutBars) (from, rise) = (Math.Max(0, from - CutBars), CutBars);
                var clip = Clip(b, from, end + SeamBars);
                Configure(clip);
                (clip.FadeInBars, clip.FadeInCurve) = (rise, FadeCurve.EqualPower);
                (clip.FadeOutBars, clip.FadeOutCurve) = (SeamBars, FadeCurve.Seam);
                laneB.Clips.Add(clip);
            }
            layersB.Add(laneB);
        }

        return new[] { bodyA }.Concat(layersA).Concat(layersB).Append(bodyB).Where(l => l.Clips.Count > 0).ToList();
    }

    public static string LayerLabel(BlendLayer layer) => layer switch
    {
        BlendLayer.Other => "Melody",
        BlendLayer.Rest => "Rest",
        _ => layer.ToString(),
    };
}
