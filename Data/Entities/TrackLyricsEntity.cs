using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SLSKDONET.Data.Entities;

/// <summary>Lyrics looked up for a track (#676). A row without text means "looked up, none found".</summary>
[Table("TrackLyrics")]
public class TrackLyricsEntity
{
    [Key]
    [MaxLength(128)]
    public string TrackUniqueHash { get; set; } = string.Empty;

    /// <summary>LRC text with timestamps; only stored when its timing belongs to this recording.</summary>
    public string? SyncedLyrics { get; set; }

    public string? PlainLyrics { get; set; }

    public bool IsInstrumental { get; set; }

    public DateTime FetchedAt { get; set; }
}
