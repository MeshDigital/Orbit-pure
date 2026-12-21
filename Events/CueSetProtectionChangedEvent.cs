namespace SLSKDONET.Events;

/// <summary>A track's stored cue-set lock changed (for example, saving a transition protected it).
/// Open editors use this to refresh their read-only state without reloading cue rows.</summary>
public sealed record CueSetProtectionChangedEvent(string TrackUniqueHash);
