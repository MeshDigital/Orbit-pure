using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SLSKDONET.Models;

namespace SLSKDONET.ViewModels;

/// <summary>
/// Where the two tracks of a mix meet: the one moment both cues sound together ("Drop 2 meets Drop 1"). It is a
/// place on the overlay's shared timeline (seconds after the mix starts), read from what the mix really does, so the
/// text never promises drops that don't land together. Moving a track keeps the place and changes which moment of
/// that track is on it.
/// </summary>
public static class MixMeeting
{
    /// <summary>Two drops this close (in beats) land together.</summary>
    private const double SameBeat = 0.5;
    /// <summary>A cue this close is the one the tracks meet on. Wider than it looks like it needs: a saved mix can sit
    /// on the beat while its cue sits on the hit, 70 ms away in a real library.</summary>
    private const double OnCue = 0.12;

    /// <summary>The two drops that land together, nearest to where the incoming track is at full level; null without any.</summary>
    public static double? FindDrops(TransitionOverlayModel mix, IEnumerable<OrbitCue> outgoing, IEnumerable<OrbitCue> incoming)
    {
        double near = Full(mix), beat = mix.BarSeconds / 4;
        var entering = incoming.Where(IsDrop).Select(c => (c.Timestamp - mix.TargetTrigger) / mix.IncomingRate).ToList();
        var pairs = from a in outgoing.Where(IsDrop).Select(c => mix.OutgoingSharedTime(c.Timestamp))
                    from b in entering
                    where Math.Abs(a - b) < SameBeat * beat && a > -beat && a < mix.WindowSeconds + beat
                    orderby Math.Abs(b - near)
                    select (double?)b;
        return pairs.FirstOrDefault();
    }

    /// <summary>Where a mix that was just loaded or planned meets: its drops, else where the incoming track is at full level.</summary>
    public static double Find(TransitionOverlayModel mix, IEnumerable<OrbitCue> outgoing, IEnumerable<OrbitCue> incoming) =>
        FindDrops(mix, outgoing, incoming) ?? Full(mix);

    private static double Full(TransitionOverlayModel mix) => mix.FaderShape is { } shape ? shape.RiseEnd * mix.ShapeSeconds : 0;

    private static bool IsDrop(OrbitCue cue) => !cue.IsLoop && cue.Role == CueRole.Drop;

    public static OrbitCue? CueOn(IEnumerable<OrbitCue> cues, double seconds) =>
        cues.Where(c => !c.IsLoop && Math.Abs(c.Timestamp - seconds) <= OnCue).MinBy(c => Math.Abs(c.Timestamp - seconds));

    /// <summary>"Drop 2" for a cue named "[DROP 2]", else the time.</summary>
    public static string Name(IEnumerable<OrbitCue> cues, double seconds)
    {
        if (CueOn(cues, seconds) is not { } cue) return CueForgeGrid.FormatTime(seconds);
        string name = cue.Name.Trim().TrimStart('[').TrimEnd(']').Trim();
        if (name.Length == 0) return CueForgeGrid.FormatTime(seconds);
        return name == name.ToUpperInvariant() && name.Any(char.IsLetter)
            ? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name.ToLowerInvariant()) : name;
    }

    /// <summary>The mix points that put <paramref name="seconds"/> of one track on the meeting place, and that place:
    /// a track with too little before its cue starts at 0:00 and the mix starts that much later.</summary>
    public static (double Source, double Target, double Meet) MeetAt(TransitionOverlayModel mix, double meet, bool isOutgoing, double seconds)
    {
        double source = mix.SourceTrigger, target = mix.TargetTrigger;
        if (isOutgoing) source += seconds - mix.OutgoingTrackTime(meet);
        else target += seconds - mix.IncomingTrackTime(meet);
        return Fit(mix, source, target, meet);
    }

    /// <summary>Starts the mix earlier or later without changing what meets.</summary>
    public static (double Source, double Target, double Meet) StartAt(TransitionOverlayModel mix, double meet, bool isOutgoing, double seconds)
    {
        double later = isOutgoing ? (seconds - mix.SourceTrigger) / mix.OutgoingRate : (seconds - mix.TargetTrigger) / mix.IncomingRate;
        later = Math.Min(later, Math.Max(0, meet));
        return Fit(mix, mix.SourceTrigger + later * mix.OutgoingRate, mix.TargetTrigger + later * mix.IncomingRate, meet - later);
    }

    private static (double, double, double) Fit(TransitionOverlayModel mix, double source, double target, double meet)
    {
        double missing = Math.Max(0, Math.Max(-source / mix.OutgoingRate, -target / mix.IncomingRate));
        return (Math.Max(0, source + missing * mix.OutgoingRate), Math.Max(0, target + missing * mix.IncomingRate), meet - missing);
    }
}
