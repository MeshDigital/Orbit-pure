using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SLSKDONET.Engine.Analysis;

namespace SLSKDONET.Services.Similarity;

/// <summary>
/// Extracts 512-dim L2-normalized LAION CLAP (<c>laion/clap-htsat-unfused</c>, Apache-2.0) audio
/// embeddings via ONNX Runtime (#699, Epic #701). Replaces the non-commercial Discogs-EffNet
/// embedding + mood/genre stack once the CLAP ONNX model asset is installed.
///
/// Expected model: <c>clap_htsat_audio_fp32.onnx</c> (exported by <c>Tools/export_clap_audio_onnx.py</c>;
/// audio encoder + projection only, no 127 MB text encoder).
/// Input:  <c>input_features [1, 1, 1001, 64]</c> from <see cref="ClapMelSpectrogramExtractor"/> (48 kHz mono).
/// Output: <c>embedding [1, 512]</c> L2-normalized.
///
/// Degrades gracefully (returns <c>null</c>) when the ONNX file is not installed yet.
/// </summary>
public sealed class ClapAudioEmbeddingExtractor : IDisposable
{
    public const int EmbeddingDimension = 512;
    public const string DefaultModelFileName = "clap_htsat_audio_fp32.onnx";

    /// <summary>Preferred CLAP ONNX model filenames (smaller quantized variants first, FP32 fallback).</summary>
    public static readonly string[] PreferredModelFileNames =
    [
        "clap_htsat_audio_fp16.onnx",
        "clap_htsat_audio_int8.onnx",
        DefaultModelFileName,
    ];

    private readonly string? _explicitModelPath;
    private string _modelPath;
    private readonly ILogger<ClapAudioEmbeddingExtractor> _logger;
    private readonly object _loadGate = new();
    private readonly SemaphoreSlim _inferenceLock = new(1, 1);

    private InferenceSession? _session;
    private bool _loadAttempted;
    private bool _loggedMissing;
    private string? _modelTag;
    private bool _disposed;

    public ClapAudioEmbeddingExtractor(
        ILogger<ClapAudioEmbeddingExtractor> logger,
        string? modelPath = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _explicitModelPath = modelPath;
        _modelPath = modelPath ?? ResolveDefaultModelPath();
    }

    private static string ResolveDefaultModelPath()
    {
        foreach (var fileName in PreferredModelFileNames)
        {
            var candidate = SLSKDONET.Services.Components.ModelFiles.Find(fileName);
            if (File.Exists(candidate)) return candidate;
        }
        return SLSKDONET.Services.Components.ModelFiles.Find(DefaultModelFileName);
    }

    public bool IsAvailable
    {
        get
        {
            EnsureSessionLoaded();
            return _session is not null;
        }
    }

    internal bool HasAttemptedLoad => _loadAttempted;

    /// <summary>Cache-invalidation model tag: <c>clap-htsat-unfused|{SHA256_8}|mel1</c>.</summary>
    public string? ModelTag
    {
        get
        {
            EnsureSessionLoaded();
            return _modelTag;
        }
    }

    /// <summary>
    /// Extracts a single L2-normalized 512-dim CLAP track embedding by averaging up to 3 deterministic
    /// 10-second crops (25%, 50%, 75%) from mono 48 kHz audio. Returns <c>null</c> if the model is
    /// unavailable or the audio is too short.
    /// </summary>
    public async Task<float[]?> ExtractAsync(float[] mono48k, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mono48k);
        EnsureSessionLoaded();
        if (_session is null) return null;

        var crops = ClapMelSpectrogramExtractor.ExtractCrops(mono48k);
        if (crops.Count == 0) return null;

        var accum = new double[EmbeddingDimension];
        int validCrops = 0;

        await _inferenceLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed || _session is null) return null;

            foreach (var mel in crops)
            {
                ct.ThrowIfCancellationRequested();
                var inputTensor = new DenseTensor<float>(
                    mel,
                    new[] { 1, 1, ClapMelSpectrogramExtractor.FrameCount, ClapMelSpectrogramExtractor.MelBins });
                var inputs = new List<NamedOnnxValue>
                {
                    NamedOnnxValue.CreateFromTensor("input_features", inputTensor)
                };

                using var results = _session.Run(inputs);
                var emb = results.First().AsEnumerable<float>().ToArray();
                if (emb.Length != EmbeddingDimension) continue;

                double norm = 0.0;
                for (int i = 0; i < EmbeddingDimension; i++) norm += (double)emb[i] * emb[i];
                norm = Math.Sqrt(norm);
                if (norm <= 1e-8) continue;

                for (int i = 0; i < EmbeddingDimension; i++) accum[i] += emb[i] / norm;
                validCrops++;
            }
        }
        finally
        {
            _inferenceLock.Release();
        }

        if (validCrops == 0) return null;

        double finalNorm = 0.0;
        for (int i = 0; i < EmbeddingDimension; i++) finalNorm += accum[i] * accum[i];
        finalNorm = Math.Sqrt(finalNorm);
        if (finalNorm <= 1e-8) return null;

        var output = new float[EmbeddingDimension];
        for (int i = 0; i < EmbeddingDimension; i++)
            output[i] = (float)(accum[i] / finalNorm);
        return output;
    }

    private void EnsureSessionLoaded()
    {
        if (_session is not null || _disposed) return;
        lock (_loadGate)
        {
            if (_session is not null || _loadAttempted || _disposed) return;

            if (_explicitModelPath is null)
                _modelPath = ResolveDefaultModelPath();

            if (string.IsNullOrWhiteSpace(_modelPath) || !File.Exists(_modelPath))
            {
                if (!_loggedMissing)
                {
                    _loggedMissing = true;
                    _logger.LogInformation("CLAP ONNX model not found at {Path}; CLAP embeddings unavailable.", _modelPath);
                }
                return;
            }

            _loadAttempted = true;
            try
            {
                using var opts = new SessionOptions();
                if (SLSKDONET.Services.Platform.OnnxExecutionProviderHelper.TryEnableHardwareProvider(opts, 0, out var provider, out _))
                    _logger.LogInformation("CLAP ONNX: using {Provider} execution provider.", provider);

                _session = new InferenceSession(_modelPath, opts);
                _modelTag = $"clap-htsat-unfused|{ComputeShortHash(_modelPath)}|mel{ClapMelSpectrogramExtractor.PreprocessingVersion}";
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "CLAP ONNX: failed to load {Path}; falling back to unavailable.", _modelPath);
                _session = null;
            }
        }
    }

    private static string ComputeShortHash(string path)
    {
        using var stream = File.OpenRead(path);
        var hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _inferenceLock.Wait();
        try
        {
            _session?.Dispose();
            _session = null;
        }
        finally
        {
            _inferenceLock.Release();
            _inferenceLock.Dispose();
        }
    }
}
