using System;
using SLSKDONET.Services;

namespace SLSKDONET.Models;

// Social: presence, 1:1 chat, chat rooms — republished from ISoulseekAdapter's raw C# events
// onto the app's own event bus so ViewModels can subscribe without holding a direct adapter
// reference, matching the existing AnalysisEvents.cs pattern.

public record UserPresenceChangedEvent(string Username, UserPresenceState Presence, bool IsPrivileged);

public record PrivateMessageReceivedEvent(Guid Id, string PeerUsername, string Message, DateTime TimestampUtc, bool IsOutgoing);

public record RoomMessageReceivedEvent(Guid Id, string RoomName, string Username, string Message, DateTime TimestampUtc, bool IsOutgoing);

public record RoomMembershipChangedEvent(string RoomName, string Username, bool Joined);

/// <summary>Someone's upload finished (sent, failed, stopped or dropped); UploadHistoryService saves it.</summary>
public record UploadFinishedEvent(SLSKDONET.Data.Entities.UploadHistoryEntity Record);

/// <summary>The upload queue or the upload history changed; the Users page reloads its "Downloading from you" list.</summary>
public record UploadsChangedEvent;

/// <summary>Published when the user clicks a chat/room notification — asks the Users page to open that thread.</summary>
public record OpenConversationRequestedEvent(string? Username, string? RoomName);

/// <summary>Published when a whole 1:1 conversation is cleared, so the Users page can drop it from the Conversations list without a full reload.</summary>
public record ConversationClearedEvent(string PeerUsername);

/// <summary>Published by UsersViewModel whenever the currently-open 1:1 chat thread changes
/// (including to null when closed) — lets NotificationCenterService skip the toast/persistent
/// notification for a message on the thread the user is already looking at, mirroring the same
/// "is this active" check UsersViewModel already does locally for its own unread-marking.</summary>
public record ActiveConversationChangedEvent(string? Username);

/// <summary>Same as <see cref="ActiveConversationChangedEvent"/>, for the currently-open chat room.</summary>
public record ActiveRoomChangedEvent(string? RoomName);

/// <summary>Published when the user clicks a peer's username in room chat (a message bubble or the
/// member roster) — asks the Users page to open that peer's profile, the same path an incoming 1:1
/// message already uses. Chat is the discovery entry point, so this closes the loop from a room full
/// of strangers to their Browse Shares / Download History / Chat surfaces.</summary>
public record OpenUserProfileRequestEvent(string Username);
