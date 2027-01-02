using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SLSKDONET.Data.Entities;

/// <summary>How far you moved one track against another by ear while they were mixed
/// (<see cref="Services.Audio.MixNudge"/>); one row for each pair, in that order.</summary>
[Table("MixNudges")]
public class MixNudgeEntity
{
    /// <summary>"outgoing|incoming" track hashes.</summary>
    [Key]
    [MaxLength(260)]
    public string Pair { get; set; } = string.Empty;

    public double Milliseconds { get; set; }
    public double OutgoingSeconds { get; set; }
    public double IncomingSeconds { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
