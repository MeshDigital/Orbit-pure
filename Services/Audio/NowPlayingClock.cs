using System;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using ReactiveUI;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Services.Audio;

/// <summary>
/// One moment of the shared player: which track is playing and where it is, plus the track mixing
/// in during an Auto-Mix transition and where it is.
/// </summary>
public readonly record struct NowPlayingSample(
    string? CurrentHash,
    double CurrentFraction,
    double CurrentLengthSeconds,
    string? IncomingHash,
    double IncomingFraction,
    bool IsPlaying)
{
    public static NowPlayingSample Nothing => new(null, 0, 0, null, 0, false);

    /// <summary>Seconds a loop has added so far to the current track (see IAudioPlayerService.LoopedSeconds).</summary>
    public double LoopedSeconds { get; init; }

    /// <summary>Where <paramref name="trackHash"/> is in its own file (0–1). Null when the player isn't
    /// on that track, as the current track or the one mixing in.</summary>
    public double? FractionOf(string? trackHash)
    {
        if (string.IsNullOrEmpty(trackHash)) return null;
        if (string.Equals(trackHash, CurrentHash, StringComparison.OrdinalIgnoreCase)) return Math.Clamp(CurrentFraction, 0, 1);
        if (string.Equals(trackHash, IncomingHash, StringComparison.OrdinalIgnoreCase)) return Math.Clamp(IncomingFraction, 0, 1);
        return null;
    }

    /// <summary>Where <paramref name="trackHash"/> is, in seconds. The player's own length counts for the
    /// current track, and <paramref name="lengthSeconds"/> (the track's known length) for one mixing in.</summary>
    public double? SecondsOf(string? trackHash, double lengthSeconds)
    {
        if (FractionOf(trackHash) is not { } fraction) return null;
        double length = string.Equals(trackHash, CurrentHash, StringComparison.OrdinalIgnoreCase) && CurrentLengthSeconds > 0
            ? CurrentLengthSeconds
            : lengthSeconds;
        return length > 0 ? fraction * length : null;
    }
}

/// <summary>
/// The shared player's position for any view that draws a track: a waveform shows its playhead
/// whenever its track is the one playing, wherever it is on screen. The current track and, during a
/// mix, the incoming one both count. Before this, each waveform needed its own hand-made link, and
/// several (the Library inspector, the transition editor's overlay and decks) never got one.
/// </summary>
public sealed class NowPlayingClock
{
    /// <summary>Sampling interval: about 30 updates a second, smooth enough for a playhead line.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(33);

    // A subject, not a lazy lookup of PlayerViewModel: the player depends on views that read this
    // clock, so resolving the player from inside Samples closes a DI cycle. The player attaches its
    // own observable once it exists (see PlayerViewModel's constructor). Replay(1) semantics keep a
    // newly attached waveform showing the current position even before the next update arrives.
    private readonly BehaviorSubject<NowPlayingSample> _samples = new(NowPlayingSample.Nothing);
    private IDisposable? _source;

    /// <summary>The app's clock. It receives samples when the player calls <see cref="Attach"/>.</summary>
    public NowPlayingClock()
    {
    }

    /// <summary>A clock fed directly by <paramref name="source"/> (tests, or a self-contained player).</summary>
    public NowPlayingClock(IObservable<NowPlayingSample> source)
    {
        Attach(source);
    }

    /// <summary>
    /// Makes <paramref name="source"/> the clock's input, replacing any previous one. The player calls
    /// this from its constructor: before that, the clock holds <see cref="NowPlayingSample.Nothing"/>.
    /// </summary>
    public void Attach(IObservable<NowPlayingSample> source)
    {
        _source?.Dispose();
        _source = source.DistinctUntilChanged().Sample(Interval).Subscribe(_samples);
    }

    /// <summary>The player's position, then every change, sampled at <see cref="Interval"/>. Not on the UI
    /// thread: observe on it before touching a control.</summary>
    public IObservable<NowPlayingSample> Samples => _samples;

    /// <summary>Samples from the app's <see cref="PlayerViewModel"/>.</summary>
    public static IObservable<NowPlayingSample> FromPlayer(PlayerViewModel player) =>
        player.WhenAnyValue(
                p => p.CurrentTrack,
                p => p.Position,
                p => p.LengthMs,
                p => p.IncomingTrack,
                p => p.IncomingPosition,
                p => p.IsPlaying,
                (current, position, lengthMs, incoming, incomingPosition, playing) => new NowPlayingSample(
                    current?.GlobalId, position, lengthMs / 1000.0,
                    incoming?.GlobalId, incomingPosition, playing) { LoopedSeconds = player.LoopedSeconds })
            .Sample(Interval);
}
