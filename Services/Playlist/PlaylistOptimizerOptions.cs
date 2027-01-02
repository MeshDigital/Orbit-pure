namespace SLSKDONET.Services.Playlist;

/// <summary>
/// Energy curve shape the optimized playlist should follow.
/// </summary>
public enum EnergyCurvePattern
{
    /// <summary>No energy shaping — pure harmonic/BPM optimization only.</summary>
    None,

    /// <summary>Build from low to high energy throughout the set.</summary>
    Rising,

    /// <summary>Start low, peak in the middle, end low. Classic wave shape.</summary>
    Wave,

    /// <summary>Maintain steady energy then spike at 2/3 in, return to steady.</summary>
    Peak,
}

/// <summary>
/// Configuration passed to <see cref="PlaylistOptimizer"/> to control weighting and constraints.
/// </summary>
public sealed record PlaylistOptimizerOptions
{
    // ── Edge weight coefficients ───────────────────────────────────────────
    /// <summary>
    /// Multiplier for Camelot key distance. Each step on the wheel = 1 unit.
    /// Default 3.0 makes harmonic compatibility the dominant factor.
    /// </summary>
    public double HarmonicWeight { get; init; } = 3.0;

    /// <summary>
    /// Multiplier for BPM difference. Normalised to 10 BPM = 1 unit by default.
    /// </summary>
    public double TempoWeight { get; init; } = 1.0;

    /// <summary>
    /// Normalisation divisor for BPM differences (default 10 → 10 BPM diff = 1 unit).
    /// </summary>
    public double TempoBpmDivisor { get; init; } = 10.0;

    /// <summary>
    /// Multiplier for EnergyScore difference (scale 1–10).
    /// </summary>
    public double EnergyWeight { get; init; } = 0.5;

    /// <summary>
    /// Multiplier for genre/style dissimilarity, sourced from
    /// <see cref="Similarity.SimilarityIndex"/> embedding cosine similarity (cost = (1 -
    /// similarity) * GenreWeight). Only applied when both tracks have an embedding and the
    /// optimizer was constructed with a <see cref="Similarity.SimilarityIndex"/> — otherwise this
    /// term is silently 0, same as the section-transition weight when phrase data is missing.
    /// Set to 0 to disable genre-aware ordering entirely.
    /// </summary>
    public double GenreWeight { get; init; } = 1.5;

    // ── Constraints ────────────────────────────────────────────────────────
    /// <summary>
    /// If set, the optimizer starts the path from this hash.
    /// </summary>
    public string? StartTrackHash { get; init; }

    /// <summary>
    /// If set, the optimizer biases the path to end near this hash (soft constraint).
    /// </summary>
    public string? EndTrackHash { get; init; }

    /// <summary>
    /// Maximum tempo jump between consecutive tracks, in BPM at 128 after half/double-time folding.
    /// Pairs exceeding this threshold are given a large penalty rather than being excluded
    /// (exclusion would make some playlists unsolvable).
    /// Default 7.68 = 6 %, the most the player can tempo-match.
    /// </summary>
    public double MaxBpmJump { get; init; } = 128.0 * AudioPlayerService.MaxTempoSyncRatio;

    /// <summary>
    /// Additional cost applied when <see cref="MaxBpmJump"/> is exceeded.
    /// </summary>
    public double BpmJumpPenalty { get; init; } = 10.0;

    /// <summary>Largest energy step (1–10 scale) without <see cref="EnergyJumpPenalty"/>. Default 9: no limit.</summary>
    public int MaxEnergyJump { get; init; } = 9;

    /// <summary>Additional cost applied when <see cref="MaxEnergyJump"/> is exceeded.</summary>
    public double EnergyJumpPenalty { get; init; } = 10.0;

    // ── Section transition matching ────────────────────────────────────────
    /// <summary>
    /// Weight applied to the outro→intro section feature distance computed by
    /// <see cref="Similarity.SectionVectorService.TransitionCostCached"/>.
    ///
    /// When &gt; 0 the optimizer prefers transitions where the energy/spectral
    /// character of track A's OUTRO closely matches the character of track B's INTRO,
    /// producing smoother mixes at the actual join point.
    ///
    /// Set to 0 to disable section-level matching entirely (pure scalar mode).
    /// Default 2.0 — on par with a 1-step harmonic mismatch on the Camelot wheel.
    /// Only effective if both tracks have phrase-detection data in the database.
    /// </summary>
    public double SectionTransitionWeight { get; init; } = 2.0;

    /// <summary>
    /// When enabled, the optimizer gives a small bonus to adjacent tracks whose drop sections
    /// are close enough for live double-drop or swap style blends.
    /// </summary>
    public bool PreferDoubleDropFriendlySequences { get; init; } = true;

    /// <summary>
    /// Bonus strength applied when <see cref="PreferDoubleDropFriendlySequences"/> is enabled.
    /// Higher values more strongly favor drop-to-drop texture continuity.
    /// </summary>
    public double DoubleDropPreferenceWeight { get; init; } = 1.25;

    // ── Energy curve ───────────────────────────────────────────────────────
    /// <summary>Desired energy curve over the set, weighed against key and tempo in the same search.</summary>
    public EnergyCurvePattern EnergyCurve { get; init; } = EnergyCurvePattern.None;

    /// <summary>Cost per energy point (1–10) a track is away from the curve at its place.</summary>
    public double EnergyCurveWeight { get; init; } = 4.0;
}
