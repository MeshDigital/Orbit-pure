namespace SLSKDONET.Events;

/// <summary>
/// A track's search went out to Soulseek. Searches go out one at a time, so a track spends most of its
/// "Searching" state waiting for this.
/// </summary>
public record TrackSearchSentEvent(string TrackHash);
