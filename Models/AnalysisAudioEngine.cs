using System;

namespace SLSKDONET.Models;

/// <summary>
/// Audio analysis backend (#700: ORBIT's built-in in-process DSP + MusicalKeyCNN is now the sole
/// tempo/key/beat-grid engine; external Essentia CLI was removed).
/// </summary>
public enum AnalysisAudioEngine
{
    /// <summary>Built-in in-process NWaves/NAudio DSP + MusicalKeyCNN (no external binary).</summary>
    InProcess = 0,
}

public static class AnalysisAudioEngineExtensions
{
    /// <summary>Parses persisted config strings (including legacy "Essentia") to InProcess.</summary>
    public static AnalysisAudioEngine ParseAudioEngine(string? value)
        => AnalysisAudioEngine.InProcess;
}
