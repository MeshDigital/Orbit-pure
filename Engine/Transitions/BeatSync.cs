using System;
using System.Collections.Generic;

namespace SLSKDONET.Engine.Transitions;

/// <summary>A track's beats as the player needs them to line two tracks up. Times are the file's own seconds.</summary>
public sealed class SyncGrid
{
    private readonly IReadOnlyList<double> _beats;
    private readonly int _downbeat;
    /// <summary>Beats per tick: 1, or 2 / 0.5 when the ticks are at half or double the BPM.</summary>
    private readonly double _perTick;

    public double Bpm { get; }

    /// <summary>The ticks are spaced at the BPM and nothing says they may be in the wrong place.</summary>
    public bool Trusted { get; }

    /// <summary>The drums were heard to hit on these beats. Without it the beats are only as good as the grid.</summary>
    public bool Heard { get; }

    public SyncGrid(double bpm, IReadOnlyList<double>? beats, double firstDownbeat, bool doubtful = false, bool heard = true)
    {
        Heard = heard;
        Bpm = Math.Max(0, bpm);
        _beats = beats ?? Array.Empty<double>();
        Trusted = Bpm > 0 && _beats.Count >= 2 && !doubtful && Services.AudioAnalysis.BeatGridFitter.HoldsBpm(_beats, Bpm);
        if (!Trusted) return;
        _perTick = (_beats[^1] - _beats[0]) / (_beats.Count - 1) * Bpm / 60 is var gap && gap > 1.5 ? 2 : gap < 0.75 ? 0.5 : 1;
        _downbeat = Nearest(firstDownbeat);
    }

    public static SyncGrid From(TrackStructure track) => new(track.Bpm, track.BeatGrid, track.FirstDownbeat, track.GridDoubtful, track.HitsHeard);

    /// <summary>Beats from the first beat of a bar to <paramref name="seconds"/>, followed along the ticks.</summary>
    public double BeatAt(double seconds)
    {
        int i = Nearest(seconds);
        return ((i - _downbeat) * _perTick) + ((seconds - _beats[i]) * Bpm / 60);
    }

    private int Nearest(double seconds)
    {
        int low = 0, high = _beats.Count - 1;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (_beats[middle] < seconds) low = middle + 1; else high = middle;
        }
        return low > 0 && seconds - _beats[low - 1] < _beats[low] - seconds ? low - 1 : low;
    }
}

/// <summary>Where two tracks' beats fall next to each other, at the speeds they play at.</summary>
public static class BeatSync
{
    /// <summary>Beats further apart than this are heard as two kicks (about 10 ms at 174 BPM).</summary>
    public const double InSyncBeats = 0.03;

    /// <summary>The tempos stay together: less than an eighth of a beat of drift over 32 bars.</summary>
    public const double SameTempo = 0.001;

    /// <summary>Both tracks beat at the same rate, half and double time included.</summary>
    public static bool SameTempoAt(double outgoingBpm, double outgoingSpeed, double incomingBpm, double incomingSpeed) =>
        outgoingBpm > 0 && incomingBpm > 0
        && Math.Abs(TempoFold.Ratio(outgoingBpm * outgoingSpeed, incomingBpm * incomingSpeed) - 1) <= SameTempo;

    /// <summary>
    /// How many beats (of the faster count) the incoming track is ahead of the outgoing one, when
    /// <paramref name="outSeconds"/> and <paramref name="inSeconds"/> sound together: between plus and minus half
    /// of <paramref name="cycle"/>, 1 to compare beats and 4 to compare bars.
    /// </summary>
    public static double Offset(SyncGrid outgoing, double outSeconds, SyncGrid incoming, double inSeconds, int cycle)
    {
        var (o, i) = Scales(outgoing, incoming);
        return Math.IEEERemainder((incoming.BeatAt(inSeconds) * i) - (outgoing.BeatAt(outSeconds) * o), cycle);
    }

    /// <summary>The moment nearest to <paramref name="outSeconds"/> at which the beats meet: at most half a beat away.</summary>
    public static double Align(SyncGrid outgoing, double outSeconds, SyncGrid incoming, double inSeconds) =>
        outSeconds + (Offset(outgoing, outSeconds, incoming, inSeconds, 1) * BeatSeconds(outgoing, incoming));

    /// <summary>The first moment from <paramref name="outSeconds"/> on at which the bars meet: less than a bar away.</summary>
    public static double NextBar(SyncGrid outgoing, double outSeconds, SyncGrid incoming, double inSeconds)
    {
        double offset = Offset(outgoing, outSeconds, incoming, inSeconds, 4);
        return outSeconds + ((offset < -1e-6 ? offset + 4 : Math.Max(0, offset)) * BeatSeconds(outgoing, incoming));
    }

    /// <summary>One beat of the faster count, in the outgoing file's seconds.</summary>
    public static double BeatSeconds(SyncGrid outgoing, SyncGrid incoming) => 60 / outgoing.Bpm / Scales(outgoing, incoming).Outgoing;

    // 87 next to 174 BPM: the slower one counts twice, so both count the same beats.
    private static (int Outgoing, int Incoming) Scales(SyncGrid outgoing, SyncGrid incoming)
    {
        double ratio = outgoing.Bpm / incoming.Bpm;
        return ratio > 1.8 ? (1, 2) : ratio < 0.55 ? (2, 1) : (1, 1);
    }
}

/// <summary>How well a mix is lined up, measured on both beat grids at the moment it starts.</summary>
public enum MixSync
{
    /// <summary>The two tempos differ: they were too far apart to match, or one of them isn't known.</summary>
    None,
    /// <summary>Same tempo; the beats don't meet, or a grid is missing or doubtful so nobody can say.</summary>
    Tempo,
    /// <summary>Same tempo and the beat grids meet, but the drums of a track are too unclear to hear whether the hits do.</summary>
    Grids,
    /// <summary>Same tempo and the beats fall together; the bars start on different beats.</summary>
    Beats,
    /// <summary>Beats and bars fall together.</summary>
    Bars,
}
