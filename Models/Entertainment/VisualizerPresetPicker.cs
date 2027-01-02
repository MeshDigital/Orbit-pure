using System;

namespace SLSKDONET.Models.Entertainment;

/// <summary>
/// Which visuals suit a track, for the full-screen player's "Auto" (energy and mood) mode and for
/// "Change visual automatically" (#846). Each set starts with the visual Auto has always picked, so
/// Auto on its own looks the same as before; the rest are the ones it may rotate to.
/// The sets are static arrays, so asking costs nothing.
/// </summary>
public static class VisualizerPresetPicker
{
    private static readonly VisualizerPreset[] Calm = { VisualizerPreset.AmbientBreath, VisualizerPreset.AuroraBands, VisualizerPreset.PlasmaMesh };
    private static readonly VisualizerPreset[] PeakFast = { VisualizerPreset.StarBurst, VisualizerPreset.NeonParticles, VisualizerPreset.DigitalRain };
    private static readonly VisualizerPreset[] Peak = { VisualizerPreset.NeonParticles, VisualizerPreset.StarBurst, VisualizerPreset.RipplePool };
    private static readonly VisualizerPreset[] High = { VisualizerPreset.CircularWave, VisualizerPreset.SpectrumBars, VisualizerPreset.RipplePool };
    private static readonly VisualizerPreset[] Mid = { VisualizerPreset.SpectrumBars, VisualizerPreset.CircularWave, VisualizerPreset.Oscilloscope };
    private static readonly VisualizerPreset[] Dark = { VisualizerPreset.AuroraBands, VisualizerPreset.PlasmaMesh, VisualizerPreset.Waterfall };
    private static readonly VisualizerPreset[] Low = { VisualizerPreset.PlasmaMesh, VisualizerPreset.AuroraBands, VisualizerPreset.PhaseScope };

    /// <summary>Every visual except the ambient one, in menu order: what plain rotation steps through.</summary>
    public static readonly VisualizerPreset[] Rotation = Array.FindAll(
        Enum.GetValues<VisualizerPreset>(), p => p != VisualizerPreset.AmbientBreath);

    /// <summary>The visuals that fit a track. Don't modify the returned array.</summary>
    /// <param name="energy">0–1.</param>
    /// <param name="bpm">Beats per minute; 0 when unknown.</param>
    /// <param name="mood">Mood tag, if any.</param>
    public static VisualizerPreset[] Fitting(double energy, double bpm, string? mood)
    {
        if (Has(mood, "ambient") || Has(mood, "sleep") || Has(mood, "meditat")) return Calm;
        if (energy > 0.8) return bpm > 140 ? PeakFast : Peak;
        if (energy > 0.6) return High;
        if (energy > 0.4) return Mid;
        if (Has(mood, "sad") || Has(mood, "dark") || Has(mood, "melanchol")) return Dark;
        return Low;
    }

    /// <summary>The visual after <paramref name="current"/> in <paramref name="set"/>, or before it when
    /// <paramref name="step"/> is -1; the first (or last) one when <paramref name="current"/> isn't in it.</summary>
    public static VisualizerPreset Next(VisualizerPreset[] set, VisualizerPreset current, int step = 1)
    {
        int i = Array.IndexOf(set, current);
        if (i < 0) return step < 0 ? set[^1] : set[0];
        return set[(i + step + set.Length) % set.Length];
    }

    private static bool Has(string? mood, string word) =>
        mood != null && mood.Contains(word, StringComparison.OrdinalIgnoreCase);
}
