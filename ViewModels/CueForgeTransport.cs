using System;
using System.Linq;
using System.Reactive.Linq;
using System.Threading.Tasks;
using ReactiveUI;
using SLSKDONET.Services;

namespace SLSKDONET.ViewModels;

/// <summary>Identity of the track the shared player's queue is on.</summary>
public sealed record CueForgeTrackRef(string Hash, string? Title, string? Artist);

/// <summary>Live state of an incoming track actively mixing on top of the current track during Auto-Mix.</summary>
public sealed record CueForgeIncomingMixInfo(
    bool IsActive,
    double ProgressPercent,
    string? PresetName,
    CueForgeTrackRef? IncomingTrack);

/// <summary>
/// What Cue Forge needs from the app's shared player. Kept narrow so the editor's transport logic
/// (borrowing the player only when you actually audition, and handing it back when you leave)
/// is unit-testable without the full <see cref="PlayerViewModel"/> graph.
/// </summary>
public interface ICueForgeTransport
{
    bool IsPlaying { get; }
    string? CurrentFilePath { get; }
    string? CurrentTrackHash { get; }
    string Title { get; }
    string Artist { get; }
    /// <summary>Playback position as a fraction of the loaded file (0..1).</summary>
    double PositionFraction { get; }
    /// <summary>The file the audio engine actually has open; null when nothing is loaded (e.g. the queue
    /// track restored at startup). Seeking only works on this file.</summary>
    string? LoadedFilePath => CurrentFilePath;
    /// <summary>Length of the loaded file in seconds; 0 when unknown.</summary>
    double LengthSeconds { get; }
    /// <summary>Output delay (Bluetooth) that <see cref="PositionChanged"/> trails the decoder by, in seconds.</summary>
    double OutputDelaySeconds => 0;
    /// <summary>The file of the queue's current track (<see cref="CurrentTrackHash"/>), or null.</summary>
    string? CurrentTrackFilePath => null;
    /// <summary>Where the decoder is, in seconds — ahead of the shown position by <see cref="OutputDelaySeconds"/>.</summary>
    double DecoderPositionSeconds => PositionFraction * LengthSeconds;

    IObservable<bool> IsPlayingChanged { get; }
    IObservable<(double Fraction, double LengthSeconds)> PositionChanged { get; }
    /// <summary>The queue's current track changed (no initial value).</summary>
    IObservable<CueForgeTrackRef?> CurrentTrackChanged { get; }
    /// <summary>Live Auto-Mix crossfade state when a 2nd track starts playing on top of the 1st.</summary>
    IObservable<CueForgeIncomingMixInfo> IncomingMixChanged => Observable.Never<CueForgeIncomingMixInfo>();

    void LoadPaused(string filePath, string title, string artist);
    void Play();
    void Pause();
    /// <summary>Pauses the shared mix (never starts it) and drops its preloaded incoming deck before cue audition.</summary>
    void SuspendMixForCueEditing() { }
    void SeekFraction(double fraction);
    /// <summary>Enables/disables the metronome click, scheduled from the beat grid (issue #222).</summary>
    void SetMetronome(IReadOnlyList<double>? beatTimes, double downbeatSeconds, bool enabled);
    Task<string?> ResolveFilePathAsync(string trackHash);

    /// <summary>Remembers where playback is before Cue Forge takes the player over (the top bar then
    /// offers "Resume playlist"). The first interruption wins.</summary>
    void MarkInterrupted() { }

    /// <summary>True from the moment Cue Forge interrupted the playlist until it is resumed: what plays now is an audition.</summary>
    bool IsInterrupted => false;

    /// <summary>Returns the player to the remembered point through the queue (re-arming the next
    /// transition). False when nothing was remembered.</summary>
    bool TryResumeInterrupted(bool play) => false;
}

/// <summary>Production <see cref="ICueForgeTransport"/> over the shared <see cref="PlayerViewModel"/>: follows the player
/// until Cue Forge takes over, then its own audition while the player stays paused.</summary>
public sealed class PlayerViewModelCueForgeTransport : ICueForgeTransport
{
    private readonly PlayerViewModel _player;
    private readonly DatabaseService? _database;

    public PlayerViewModelCueForgeTransport(PlayerViewModel player, DatabaseService? database)
    {
        _player = player;
        _database = database;
        IsPlayingChanged = player.WhenAnyValue(p => p.IsAuditioning, p => p.AuditionIsPlaying, p => p.IsPlaying,
            (audition, auditionPlays, playerPlays) => audition ? auditionPlays : playerPlays);
        PositionChanged = player.WhenAnyValue(p => p.IsAuditioning, p => p.AuditionPosition, p => p.AuditionLengthMs, p => p.Position, p => p.LengthMs,
            (audition, at, length, playerAt, playerLength) => audition ? ((double)at, length / 1000.0) : ((double)playerAt, playerLength / 1000.0));
        CurrentTrackChanged = player.WhenAnyValue(p => p.CurrentTrack)
            .Skip(1)
            .Select(t => t?.GlobalId is { Length: > 0 } hash ? new CueForgeTrackRef(hash, t.Title, t.Artist) : null)
            .DistinctUntilChanged(r => r?.Hash);
        IncomingMixChanged = player.WhenAnyValue(
                p => p.IsCrossfading,
                p => p.CrossfadeProgressPercent,
                p => p.ActiveCrossfadePresetName,
                (active, pct, preset) =>
                {
                    CueForgeTrackRef? incoming = null;
                    if (active)
                    {
                        var next = player.UpNextQueue.FirstOrDefault();
                        if (next?.GlobalId is { Length: > 0 } nextHash)
                            incoming = new CueForgeTrackRef(nextHash, next.Title, next.Artist);
                    }
                    return new CueForgeIncomingMixInfo(active, Math.Clamp(pct, 0, 100), preset, incoming);
                });
    }

    public bool IsPlaying => _player.IsAuditioning ? _player.AuditionIsPlaying : _player.IsPlaying;
    public string? CurrentFilePath => _player.CurrentFilePath;
    public string? LoadedFilePath => _player.LoadedFilePath;
    public string? CurrentTrackHash => _player.CurrentTrack?.GlobalId;
    public string Title => _player.TrackTitle;
    public string Artist => _player.TrackArtist;
    public double PositionFraction => _player.IsAuditioning ? _player.AuditionPosition : _player.Position;
    public double LengthSeconds => (_player.IsAuditioning ? _player.AuditionLengthMs : _player.LengthMs) / 1000.0;
    public double OutputDelaySeconds => _player.OutputDelaySeconds;
    public string? CurrentTrackFilePath => _player.CurrentTrack?.Model?.ResolvedFilePath;
    public double DecoderPositionSeconds => _player.DecoderPositionSeconds;

    public IObservable<bool> IsPlayingChanged { get; }
    public IObservable<(double Fraction, double LengthSeconds)> PositionChanged { get; }
    public IObservable<CueForgeTrackRef?> CurrentTrackChanged { get; }
    public IObservable<CueForgeIncomingMixInfo> IncomingMixChanged { get; }

    public void LoadPaused(string filePath, string title, string artist) => _player.LoadForAudition(filePath, title);

    public void Play()
    {
        if (_player.IsAuditioning) _player.PlayAudition();
        else if (!_player.IsPlaying) _player.TogglePlayPauseCommand.Execute(null);
    }

    public void Pause()
    {
        if (_player.IsAuditioning) _player.PauseAudition();
        else if (_player.IsPlaying) _player.TogglePlayPauseCommand.Execute(null);
    }
    public void SuspendMixForCueEditing() => _player.SuspendMixForCueEditing();

    public void SeekFraction(double fraction)
    {
        float at = (float)Math.Clamp(fraction, 0.0, 1.0);
        if (_player.IsAuditioning) _player.SeekAudition(at);
        else _player.Seek(at);
    }

    public void SetMetronome(IReadOnlyList<double>? beatTimes, double downbeatSeconds, bool enabled) =>
        _player.SetMetronome(beatTimes, downbeatSeconds, enabled);

    public void MarkInterrupted() => _player.BeginAudition();
    public bool IsInterrupted => _player.IsAuditioning;

    public bool TryResumeInterrupted(bool play)
    {
        if (!_player.IsAuditioning && !_player.HasResumePoint) return false;
        _player.ResumeInterrupted(play);
        return true;
    }

    public async Task<string?> ResolveFilePathAsync(string trackHash) =>
        _database == null ? null : await _database.GetLocalFilePathByHashAsync(trackHash);
}
