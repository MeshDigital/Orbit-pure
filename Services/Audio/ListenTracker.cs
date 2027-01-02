using System;

namespace SLSKDONET.Services.Audio;

/// <summary>
/// Decides when a track counts as played: after 30 seconds of real listening, or half of a track
/// shorter than a minute. Jumping around in the waveform and pausing add nothing.
/// </summary>
public sealed class ListenTracker
{
    public const double SecondsToCount = 30;

    /// <summary>A bigger step between two clock ticks is a jump, not listening.</summary>
    private const long MaxStepMs = 5000;

    private long? _lastMs;
    private long _heardMs;
    private bool _counted;

    public string? TrackHash { get; private set; }

    /// <summary>A track starts (also when it repeats).</summary>
    public void Start(string? trackHash)
    {
        TrackHash = trackHash;
        _lastMs = null;
        _heardMs = 0;
        _counted = false;
    }

    /// <summary>A clock tick. True once per start: the moment the track counts as played.</summary>
    public bool Advance(long positionMs, long lengthMs)
    {
        var step = positionMs - (_lastMs ?? positionMs);
        _lastMs = positionMs;
        if (_counted || string.IsNullOrEmpty(TrackHash)) return false;
        if (step is > 0 and <= MaxStepMs) _heardMs += step;

        var needed = lengthMs > 0 ? Math.Min(SecondsToCount * 1000, lengthMs / 2.0) : SecondsToCount * 1000;
        if (_heardMs < needed) return false;
        return _counted = true;
    }
}
