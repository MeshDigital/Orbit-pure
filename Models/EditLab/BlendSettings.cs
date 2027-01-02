using System;
using System.Collections.Generic;
using System.Linq;

namespace SLSKDONET.Models.EditLab;

/// <summary>A part of the sound that changes hands on its own during a blend.</summary>
public enum BlendLayer
{
    Vocals,
    Drums,
    Bass,
    Other,
    /// <summary>Everything above the bass, for blends of tracks without separated stems.</summary>
    Rest,
}

/// <summary>
/// When one layer changes hands, as fractions of the blend (0 = its start, 1 = its end): the
/// outgoing track fades from <see cref="OutFrom"/> to <see cref="OutTo"/>, the incoming one rises
/// from <see cref="InFrom"/> to <see cref="InTo"/>. Equal values are a clean cut.
/// </summary>
public sealed record BlendMove(double OutFrom, double OutTo, double InFrom, double InTo)
{
    /// <summary>The same move with every value inside 0..1 and no fade ending before it starts.</summary>
    public BlendMove Normalized()
    {
        static double Unit(double v) => double.IsFinite(v) ? Math.Clamp(v, 0, 1) : 0;
        double outFrom = Unit(OutFrom), inFrom = Unit(InFrom);
        return new BlendMove(outFrom, Math.Max(outFrom, Unit(OutTo)), inFrom, Math.Max(inFrom, Unit(InTo)));
    }
}

/// <summary>A named set of moves, built in or saved by the user. Fits any blend length.</summary>
public sealed class BlendRecipe
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public Dictionary<BlendLayer, BlendMove> Moves { get; set; } = new();

    public static IReadOnlyList<BlendLayer> StemLayers { get; } = new[] { BlendLayer.Vocals, BlendLayer.Drums, BlendLayer.Bass, BlendLayer.Other };
    public static IReadOnlyList<BlendLayer> BandLayers { get; } = new[] { BlendLayer.Rest, BlendLayer.Bass };

    private static BlendRecipe Make(string name, string description, BlendMove vocals, BlendMove drums, BlendMove bass, BlendMove other, BlendMove rest) => new()
    {
        Name = name,
        Description = description,
        Moves = new()
        {
            [BlendLayer.Vocals] = vocals, [BlendLayer.Drums] = drums, [BlendLayer.Bass] = bass, [BlendLayer.Other] = other, [BlendLayer.Rest] = rest,
        },
    };

    public static IReadOnlyList<BlendRecipe> BuiltIn { get; } = new[]
    {
        Make("Bass swap", "Track B's drums and melody slide in first. The basslines swap on one beat, halfway. Then track A leaves.",
            vocals: new(0.25, 0.5, 0.5, 0.75), drums: new(0.5, 1, 0, 0.25), bass: new(0.5, 0.5, 0.5, 0.5), other: new(0.5, 1, 0.25, 0.5), rest: new(0.5, 1, 0, 0.5)),
        Make("Long and smooth", "Everything crosses over slowly. Only the bass swaps quickly, so two basslines never fight.",
            vocals: new(0, 0.5, 0.5, 1), drums: new(0, 1, 0, 1), bass: new(0.4375, 0.5, 0.5, 0.5625), other: new(0, 1, 0, 1), rest: new(0, 1, 0, 1)),
        Make("Vocal over", "Track A's vocal keeps going on top of track B's music, and leaves at the end.",
            vocals: new(0.875, 1, 1, 1), drums: new(0.25, 0.5, 0, 0.25), bass: new(0.25, 0.25, 0.25, 0.25), other: new(0, 0.25, 0.25, 0.5), rest: new(0.5, 1, 0, 0.25)),
        Make("Drum bridge", "Track A strips down to its drums, track B's drums take over, then the rest of track B comes in.",
            vocals: new(0, 0.125, 1, 1), drums: new(0.5, 0.75, 0.25, 0.5), bass: new(0.25, 0.25, 0.75, 0.75), other: new(0, 0.25, 0.75, 1), rest: new(0.25, 0.75, 0.25, 0.75)),
        Make("Tease and drop", "Track B's melody rises under track A and the bass drops away. Everything else swaps at once as the blend ends.",
            vocals: new(1, 1, 1, 1), drums: new(1, 1, 1, 1), bass: new(0.75, 0.75, 1, 1), other: new(0.75, 1, 0, 1), rest: new(1, 1, 0.5, 1)),
    };

    /// <summary>All five moves, valid, with the first built-in filling any gap.</summary>
    public static Dictionary<BlendLayer, BlendMove> CompleteMoves(IReadOnlyDictionary<BlendLayer, BlendMove>? moves) =>
        Enum.GetValues<BlendLayer>().ToDictionary(l => l,
            l => (moves != null && moves.TryGetValue(l, out var m) && m != null ? m : BuiltIn[0].Moves[l]).Normalized());
}

/// <summary>A prepared blend from track A into track B. Stored in the project; <c>BlendLayout</c> turns it into clips.</summary>
public sealed class BlendSettings
{
    public string TrackA { get; set; } = "";
    public string TrackB { get; set; } = "";

    /// <summary>Where the blend starts in track A, in bars from its first downbeat.</summary>
    public double OutBar { get; set; }
    /// <summary>The bar of track B that sounds at the start of the blend, from its first downbeat.</summary>
    public double InBar { get; set; }
    public int LengthBars { get; set; } = 16;

    /// <summary>True: vocals, drums, bass and melody move separately. False: only the bass and the rest do (no stems needed).</summary>
    public bool UseStems { get; set; }
    /// <summary>Bring track B to track A's measured loudness.</summary>
    public bool MatchLevel { get; set; } = true;
    /// <summary>See <see cref="EditClip.KeyLock"/>.</summary>
    public bool KeyLock { get; set; } = true;
    /// <summary>Plays track B this much later (or earlier when negative).</summary>
    public double NudgeMs { get; set; }

    /// <summary>The recipe the moves came from; cleared once a move is changed by hand.</summary>
    public string? RecipeName { get; set; }
    public Dictionary<BlendLayer, BlendMove> Moves { get; set; } = BlendRecipe.CompleteMoves(null);
}
