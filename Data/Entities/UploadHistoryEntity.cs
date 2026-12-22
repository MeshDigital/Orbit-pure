using System;
using System.ComponentModel.DataAnnotations;

namespace SLSKDONET.Data.Entities;

/// <summary>
/// One file someone asked for from this library, written when it finished: sent, failed, stopped
/// while uploading, or dropped before it started. Feeds the Users page's "Downloading from you" list
/// and the Uploads tab of each person.
/// </summary>
public class UploadHistoryEntity
{
    public const string Completed = "Completed";
    public const string Failed = "Failed";
    public const string Stopped = "Stopped";
    public const string Dropped = "Dropped";

    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(128)]
    public string PeerUsername { get; set; } = string.Empty;

    /// <summary>The file as the person asked for it (the shared path they see).</summary>
    [Required]
    public string Filename { get; set; } = string.Empty;

    public long SizeBytes { get; set; }

    public DateTime RequestedAtUtc { get; set; }

    public DateTime FinishedAtUtc { get; set; }

    /// <summary><see cref="Completed"/>, <see cref="Failed"/>, <see cref="Stopped"/> or <see cref="Dropped"/>.</summary>
    [Required, MaxLength(16)]
    public string Outcome { get; set; } = Completed;
}
