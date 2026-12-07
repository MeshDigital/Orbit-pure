using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SLSKDONET.Services.Audio.Separation;
using SLSKDONET.Services.Similarity;

namespace SLSKDONET.Services.Components;

/// <summary>
/// Checks whether optional AI model packs (LAION CLAP, Demucs stems, CUE-DETR) are installed
/// and produces concise, actionable guidance for pages that benefit from them (Analysis, Cue Forge).
/// </summary>
public static class OptionalModelsAdvisor
{
    public static bool HasClapModel(string? baseDirectory = null, string? downloadDirectory = null)
        => ClapAudioEmbeddingExtractor.PreferredModelFileNames.Any(f => ModelFiles.Exists(f, baseDirectory, downloadDirectory))
           && ModelFiles.Exists("clap_text_prototypes.json", baseDirectory, downloadDirectory);

    public static bool HasCueDetrModel(string? baseDirectory = null, string? downloadDirectory = null)
        => ModelFiles.Exists("cue-detr.onnx", baseDirectory, downloadDirectory);

    public static bool HasAnyStemModel(string? baseDirectory = null, string? downloadDirectory = null)
    {
        var dirs = new[]
        {
            ModelFiles.BundledDirectory(baseDirectory),
            ModelFiles.LegacyEssentiaModelsDirectory(baseDirectory),
            downloadDirectory ?? ComponentCatalog.ModelsDirectory,
            DemucsModelManager.GetUserModelDirectory(),
        };

        return dirs.Any(dir =>
            File.Exists(Path.Combine(dir, DemucsModelManager.HtDemucsExtStftFileName))
            || File.Exists(Path.Combine(dir, DemucsModelManager.HtDemucsFileName))
            || DemucsModelManager.HtDemucsFtFiles.All(f => File.Exists(Path.Combine(dir, f.FileName)))
            || DemucsModelManager.HtDemucsFtExtStftFiles.All(f => File.Exists(Path.Combine(dir, f.FileName))));
    }

    /// <summary>
    /// Returns a recommendation message for the Analysis page when optional AI packs are missing,
    /// or <c>null</c> when all recommended packs are installed.
    /// </summary>
    public static string? BuildAnalysisRecommendation(string? baseDirectory = null, string? downloadDirectory = null)
    {
        var missing = new List<string>();
        if (!HasClapModel(baseDirectory, downloadDirectory))
            missing.Add("LAION CLAP (genre, mood & similar tracks)");
        if (!HasAnyStemModel(baseDirectory, downloadDirectory))
            missing.Add("GPU Stems (vocal scan & Edit Lab)");
        if (!HasCueDetrModel(baseDirectory, downloadDirectory))
            missing.Add("CUE-DETR (AI cue points)");

        if (missing.Count == 0) return null;
        return $"Optional AI models are recommended to enhance accuracy. Not installed yet: {string.Join(", ", missing)}.";
    }

    /// <summary>
    /// Returns a compact recommendation message for Cue Forge when CUE-DETR or a stem model is missing,
    /// or <c>null</c> when both are installed.
    /// </summary>
    public static string? BuildCueForgeRecommendation(string? baseDirectory = null, string? downloadDirectory = null)
    {
        var missing = new List<string>();
        if (!HasCueDetrModel(baseDirectory, downloadDirectory))
            missing.Add("CUE-DETR (AI cues)");
        if (!HasAnyStemModel(baseDirectory, downloadDirectory))
            missing.Add("GPU Stems (vocal waveform band)");

        if (missing.Count == 0) return null;
        return $"Optional AI models are recommended to enhance cue & vocal accuracy ({string.Join(", ", missing)}).";
    }
}
