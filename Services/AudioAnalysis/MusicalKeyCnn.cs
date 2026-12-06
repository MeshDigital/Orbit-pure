using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SLSKDONET.Services.Export;

namespace SLSKDONET.Services.AudioAnalysis;

/// <summary>A key from <see cref="MusicalKeyCnn"/>: the best class, its probability, and the runner-up.</summary>
/// <param name="Key">The key (Camelot, Open Key and musical names).</param>
/// <param name="Probability">Softmax probability of <paramref name="Key"/>, 0–1.</param>
/// <param name="RunnerUp">The second most likely key.</param>
/// <param name="RunnerUpProbability">Its probability.</param>
public sealed record MusicalKeyEstimate(MusicalKeyInfo Key, float Probability, MusicalKeyInfo RunnerUp, float RunnerUpProbability)
{
    /// <summary>"A" for "Am", "F#" for "F#" (the tonic as the analysis rows store it).</summary>
    public string Tonic => Key.Musical.TrimEnd('m');

    /// <summary>"minor" or "major".</summary>
    public string Scale => Key.Camelot.EndsWith('A') ? "minor" : "major";
}

/// <summary>
/// Key detection with MusicalKeyCNN (#698): https://github.com/a1ex90/MusicalKeyCNN, MIT code and
/// weights, a re-implementation of Korzeniowski &amp; Widmer (2018). A small (1.9 MB) all-convolution
/// network over a CQT of the whole track (<see cref="MusicalKeyCqt"/>), 24 classes: 0–11 Camelot
/// 1A–12A, 12–23 Camelot 1B–12B. Exported to ONNX by Tools/export_musicalkeycnn_onnx.py.
///
/// Degrades instead of throwing: when the model file is missing or fails to load,
/// <see cref="IsAvailable"/> is false and <see cref="Detect"/> returns null (logged once).
/// </summary>
public sealed class MusicalKeyCnn : IDisposable
{
    public const string ModelFileName = "musicalkeycnn.onnx";

    private readonly string _modelPath;
    private readonly ILogger? _logger;
    private readonly object _gate = new();
    private InferenceSession? _session;
    private bool _loadAttempted;
    private bool _disposed;

    /// <param name="modelPath">The ONNX file; default Tools/Models/musicalkeycnn.onnx next to the app.</param>
    public MusicalKeyCnn(ILogger<MusicalKeyCnn>? logger = null, string? modelPath = null)
    {
        _logger = logger;
        _modelPath = modelPath ?? DefaultModelPath;
    }

    public static string DefaultModelPath => Path.Combine(AppContext.BaseDirectory, "Tools", "Models", ModelFileName);

    public bool IsAvailable
    {
        get
        {
            EnsureLoaded();
            return _session is not null;
        }
    }

    /// <summary>The key of mono 44.1 kHz audio; null when the model is unavailable or the audio is under ~3 s.</summary>
    public MusicalKeyEstimate? Detect(ReadOnlySpan<float> mono44k)
    {
        EnsureLoaded();
        if (_session is null) return null;

        var spec = MusicalKeyCqt.Compute(mono44k, out int frames);
        if (spec is null) return null;
        var logits = Run(spec, frames);
        return logits is null ? null : Estimate(logits);
    }

    /// <summary>Runs the network on a model input from <see cref="MusicalKeyCqt.Compute"/>; null when unavailable.</summary>
    public float[]? Run(float[] spec, int frames)
    {
        EnsureLoaded();
        lock (_gate)
        {
            if (_session is null || _disposed) return null;
            var input = new DenseTensor<float>(spec, new[] { 1, 1, MusicalKeyCqt.Bins, frames });
            using var results = _session.Run(new[] { NamedOnnxValue.CreateFromTensor("cqt", input) });
            return results.First().AsEnumerable<float>().ToArray();
        }
    }

    /// <summary>The key for 24 class scores (softmax over them).</summary>
    public static MusicalKeyEstimate Estimate(IReadOnlyList<float> logits)
    {
        if (logits.Count != 24) throw new ArgumentException("MusicalKeyCNN has 24 classes.", nameof(logits));
        double max = logits.Max();
        var p = logits.Select(l => Math.Exp(l - max)).ToArray();
        double sum = p.Sum();
        var order = Enumerable.Range(0, 24).OrderByDescending(i => p[i]).ToArray();
        return new MusicalKeyEstimate(KeyOf(order[0]), (float)(p[order[0]] / sum), KeyOf(order[1]), (float)(p[order[1]] / sum));
    }

    /// <summary>Class 0–23 → key: 0–11 are Camelot 1A–12A (minor), 12–23 are 1B–12B (major).</summary>
    public static MusicalKeyInfo KeyOf(int cls)
    {
        string camelot = $"{cls % 12 + 1}{(cls < 12 ? 'A' : 'B')}";
        return KeyNotation.TryParse(camelot, out var info)
            ? info
            : throw new InvalidOperationException($"No key for Camelot {camelot}.");
    }

    private void EnsureLoaded()
    {
        if (_loadAttempted) return;
        lock (_gate)
        {
            if (_loadAttempted || _disposed) return;
            _loadAttempted = true;
            if (!File.Exists(_modelPath))
            {
                _logger?.LogInformation("[MusicalKeyCnn] Model not found at {Path}; key detection with it is off.", _modelPath);
                return;
            }
            try
            {
                using var options = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = 2 };
                _session = new InferenceSession(_modelPath, options);
            }
            catch (Exception ex) when (ex is OnnxRuntimeException or IOException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(ex, "[MusicalKeyCnn] Could not load {Path}; key detection with it is off.", _modelPath);
                _session = null;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _session?.Dispose();
            _session = null;
        }
    }
}
