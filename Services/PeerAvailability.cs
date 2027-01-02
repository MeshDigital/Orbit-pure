using System;
using SLSKDONET.Models;

namespace SLSKDONET.Services;

/// <summary>
/// The one rule for how available a peer is. Soulseek reports a free upload slot and a queue length
/// separately. The queue counts files waiting for everyone, not for us: a peer with a free slot starts
/// right away however long it is. Measured 2026-12-21: 13 of 13 free-slot peers with 121 to 3,135
/// files queued started within about 3 seconds.
/// </summary>
public static class PeerAvailability
{
    /// <summary>The files we would have to wait behind: none when a slot is free.</summary>
    public static int FilesAhead(bool hasFreeUploadSlot, int queueLength)
        => hasFreeUploadSlot ? 0 : Math.Max(0, queueLength);

    /// <inheritdoc cref="FilesAhead(bool, int)"/>
    public static int FilesAhead(Track track) => FilesAhead(track.HasFreeUploadSlot, track.QueueLength);

    /// <summary>True when an upload can start without waiting.</summary>
    public static bool CanStartNow(Track track) => FilesAhead(track) == 0;

    /// <summary>
    /// Whether a peer is within the "max queue" setting, which only limits peers without a free slot.
    /// A limit of 0 or less means no limit. <paramref name="freeSlotIgnoresQueue"/> is the temporary off
    /// switch <see cref="Configuration.AppConfig.FreeSlotIgnoresQueueLimit"/>.
    /// </summary>
    public static bool IsWithinQueueLimit(bool hasFreeUploadSlot, int queueLength, int maxQueueLength, bool freeSlotIgnoresQueue = true)
        => maxQueueLength <= 0 || FilesAhead(freeSlotIgnoresQueue && hasFreeUploadSlot, queueLength) <= maxQueueLength;
}
