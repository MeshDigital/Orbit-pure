using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SLSKDONET.Data.Entities;

[Table("audio_analysis")]
public class AudioAnalysisEntity
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// Foreign key link to the LibraryEntry via TrackUniqueHash.
    /// </summary>
    [Required]
    public string TrackUniqueHash { get; set; } = string.Empty;

    public int Bitrate { get; set; }
    public int SampleRate { get; set; }
    public int Channels { get; set; }
    public string Codec { get; set; } = string.Empty;
    public long DurationMs { get; set; }
    
    // Loudness & Dynamics
    public double LoudnessLufs { get; set; }
    public double TruePeakDb { get; set; }
    public double DynamicRange { get; set; }



    public DateTime AnalyzedAt { get; set; } = DateTime.UtcNow;

    // Phase 13: Cognitive Features (Moved to AudioFeaturesEntity)
    // Removed: Danceability, Arousal, Valence, Sadness, IsInstrumental, InstrumentalProbability, MusicalStyle
    
    // --- Phase 21: Deep Learning Cortex (Vectors) ---
    // Storing 128-float array as a JSON string for database compatibility
    public string? VectorEmbeddingJson { get; set; } 

    [NotMapped]
    public float[]? VectorEmbedding 
    {
        get => string.IsNullOrEmpty(VectorEmbeddingJson) 
               ? null 
               : System.Text.Json.JsonSerializer.Deserialize<float[]>(VectorEmbeddingJson);
        set => VectorEmbeddingJson = value == null 
               ? null 
               : System.Text.Json.JsonSerializer.Serialize(value);
    }

    // Phase 3.5: Integrity Scout (Sonic Truth)
    public bool IsUpscaled { get; set; }
    public string SpectralHash { get; set; } = string.Empty; // For deduplication/verification
    public int FrequencyCutoff { get; set; } // e.g. 16000 for 128kbps, 20000+ for 320kbps
    public double QualityConfidence { get; set; } // 0.0 - 1.0

    // Corruption detection
    public CorruptionStatus CorruptionStatus { get; set; } = CorruptionStatus.Unknown;
    public string? CorruptionDetails { get; set; }
    public DateTime? LastIntegrityScanAt { get; set; }
}

public enum CorruptionStatus
{
    Unknown = 0,
    Clean   = 1,
    Warning = 2,
    Fatal   = 3,
    /// <summary>
    /// Had glitches (<see cref="Warning"/>); the user listened and kept it. Later scans that find the
    /// same kind of glitch leave it kept, off the issue list; one that finds it damaged
    /// (<see cref="Fatal"/>) brings it back.
    /// </summary>
    Kept    = 4
}
