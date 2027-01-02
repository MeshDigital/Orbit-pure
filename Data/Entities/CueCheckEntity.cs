using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SLSKDONET.Data.Entities;

/// <summary>"I listened, these cues are good": one row per track you checked in Cue Forge. It locks nothing.</summary>
[Table("CueChecks")]
public class CueCheckEntity
{
    [Key]
    [MaxLength(128)]
    public string TrackUniqueHash { get; set; } = string.Empty;

    public DateTime CheckedAtUtc { get; set; }

    /// <summary>The automatic cues you approved (<c>CueCheckStore.Describe</c>). One that isn't among them came
    /// later, so the track needs a look again.</summary>
    public string AutoCues { get; set; } = string.Empty;
}
