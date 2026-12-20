using System;

namespace SLSKDONET.Events;

/// <summary>A transition editor instance saved or forgot a pair's transition.</summary>
public sealed record MixTransitionSavedEvent(Guid OutgoingPlaylistTrackId, Guid IncomingPlaylistTrackId);

/// <summary>The stored cue rows for a track changed through the shared cue editor.</summary>
public sealed record CuePointsSavedEvent(string TrackHash);
