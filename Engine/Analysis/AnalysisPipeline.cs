using System;
using System.Collections.Generic;
using SLSKDONET.Engine.Snapping;
using SLSKDONET.Models;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.AudioAnalysis;

namespace SLSKDONET.Engine.Analysis;

/// <summary>
/// Compiled result of the curation analysis pipeline.
/// </summary>
public sealed class AnalysisPipelineResult
{
    public float Bpm { get; set; }
    public double DurationSeconds { get; set; }
    public IReadOnlyList<TransientDataPoint> Transients { get; set; } = Array.Empty<TransientDataPoint>();
    public IReadOnlyList<double> HarmonicResets { get; set; } = Array.Empty<double>();
    public IReadOnlyList<double> DrumSignatureChanges { get; set; } = Array.Empty<double>();

    // ── Tier-1: RMS energy curve (1s windows, 3-tier normalized) ──────────
    public float[] EnergyCurve { get; set; } = Array.Empty<float>();

    // ── Tier-2: Spectral Flux Novelty (half-wave rectified STFT delta) ────
    // High values = sudden spectral change → build peaks and drop onsets.
    // Resolution: one value per hopSize/sampleRate seconds (~11ms at 512/44100).
    public float[] SpectralFluxNovelty { get; set; } = Array.Empty<float>();

    // ── Tier-3: Sub-bass energy curve (20–120 Hz, 0.5s windows) ──────────
    // Critical for DnB: bass dropouts before drops are the most stable drop signature.
    public float[] SubBassEnergyCurve { get; set; } = Array.Empty<float>();

    // ── Detected structural events (from new engines) ─────────────────────
    /// <summary>Timestamps where sub-bass energy drops to <25% of track mean (start of breakdown).</summary>
    public IReadOnlyList<double> SubBassDropoutTimestamps { get; set; } = Array.Empty<double>();

    /// <summary>Timestamps where sub-bass energy returns to >60% of track mean after a dropout (drop hit).
    /// <see cref="AnalysisPipelineResultBuilder"/> has already applied
    /// <see cref="SubBassDropoutEngine.ReturnWindowCompensationSeconds"/>; consumers must not shift them again.</summary>
    public IReadOnlyList<double> SubBassReturnTimestamps { get; set; } = Array.Empty<double>();

    /// <summary>Spectral flux novelty peaks with build confirmation — high-confidence drop candidates.</summary>
    public IReadOnlyList<(double DropSeconds, double BuildStartSeconds, float Strength)> NoveltyDropSignatures { get; set; }
        = Array.Empty<(double, double, float)>();

    /// <summary>Timestamps where a House/Techno "structural stripping" breakdown begins (kick+bass
    /// transients confirmed absent, not just quiet) — from <see cref="StructuralStrippingEngine"/>.</summary>
    public IReadOnlyList<double> StructuralStrippingStartTimestamps { get; set; } = Array.Empty<double>();

    /// <summary>Timestamps where a structural-stripping breakdown ends with a confirmed kick
    /// re-entry (onset-density spike, not just a gradual swell).</summary>
    public IReadOnlyList<double> StructuralStrippingReturnTimestamps { get; set; } = Array.Empty<double>();

    // ── Essentia AI signals (fed in from TrackAnalysisOutput when available) ───
    /// <summary>0–1. From Essentia HighLevel voice_instrumental model. >0.7 = likely instrumental section.</summary>
    public float EssentiaInstrumentalProbability { get; set; } = 0.5f;

    /// <summary>0–1. From Essentia HighLevel mood_aggressive model. High = likely drop/build energy.</summary>
    public float EssentiaAggressiveProbability { get; set; } = 0f;

    /// <summary>0–1. From Essentia HighLevel danceability model.</summary>
    public float EssentiaDanceability { get; set; } = 0.5f;

    /// <summary>
    /// Structural phrase segments (Intro/Build/Drop/Breakdown/Outro) — from Rekordbox's own phrase
    /// analysis or ORBIT's rule-based structure analysis, via AnalysisPipelineResultBuilder.
    /// </summary>
    public IReadOnlyList<PhraseSegment> PhraseSegments { get; set; } = Array.Empty<PhraseSegment>();

    /// <summary>The stored tri-band waveform (low | mid | high, one byte each), when it is current. Cue
    /// generation looks for the bass returns in it (<see cref="Cueing.WaveformDropFinder"/>).</summary>
    public byte[]? Waveform { get; set; }

    /// <summary>Samples per band in <see cref="Waveform"/>.</summary>
    public int WaveformSampleCount { get; set; }

    /// <summary>Stored per-beat timestamps (seconds) from <see cref="Data.Entities.AudioFeaturesEntity.BeatGridJson"/> when available.</summary>
    public IReadOnlyList<double> BeatTimes { get; set; } = Array.Empty<double>();

    /// <summary>True when bar phase (which beat is Beat 1) comes from a trusted source (user-verified or Rekordbox PQTZ grid).</summary>
    public bool TrustBarPhase { get; set; }

    /// <summary>
    /// Detected first-drop timestamp reported by the analysis (the value shown as "Time till drop"),
    /// when one is stored. It is a consensus of the analysis rather than a single raw DSP candidate,
    /// so <see cref="Cueing.CueGenerationService"/> uses it to corroborate (never to override) the
    /// phrase and sub-bass candidates — several independent signals landing on the same timestamp is
    /// what tells them apart from an early false bass return.
    /// </summary>
    public double? HintedDropTimestamp { get; set; }

    /// <summary>First audible sound (seconds), when detected — used to anchor the Intro/load cue (issue #224).</summary>
    public double? MusicStartSeconds { get; set; }

    /// <summary>
    /// Detected (sub-)genre hint, e.g. "DnB", "TechHouse", "MelodicTechno". Used by
    /// <see cref="Cueing.CueGenerationService"/>'s DSP path to weight drop-candidate signals —
    /// continuous-bassline genres (techno, tech house) lean more on the broadband energy-jump
    /// signal since sub-bass dropout detection assumes a real bass breakdown that those genres
    /// often don't have.
    /// </summary>
    public string? Genre { get; set; }

    /// <summary>The genre whose drop rules (bars before and after the drop, [OUT]) to use when you picked one
    /// for the set you're cueing; null follows <see cref="Genre"/>.</summary>
    public string? DropRuleGenre { get; set; }

    /// <summary>
    /// Confidence of <see cref="Genre"/> (0–1), copied from the stored analysis. A low-confidence
    /// genre label must not override a strong BPM bracket — e.g. a 175 BPM DnB track tagged
    /// "Techno" at 0.18 confidence is Breakbeat, not TechHouse.
    /// </summary>
    public float GenreConfidence { get; set; } = 1f;

    /// <summary>Where <see cref="Genre"/> came from. Model-inferred labels are advisory at
    /// breakbeat tempos; user/local tags are authoritative.</summary>
    public GenreSource GenreSource { get; set; } = GenreSource.Unknown;

    /// <summary>The metadata-first genre behind <see cref="Genre"/> (GA8 #253); null when the caller
    /// passed none and <see cref="Genre"/> is the audio model's label.</summary>
    public GenreFusion.ResolvedGenre? ResolvedGenre { get; set; }
}
