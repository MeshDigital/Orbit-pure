using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SLSKDONET.Models.Stem;

namespace SLSKDONET.Services.Audio.Separation;

/// <summary>
/// IStemSeparator implementation running Demucs v4 ONNX models: Vocals, Drums, Bass, Other.
/// The model set comes from <see cref="DemucsModelManager"/>: the htdemucs_ft bag (one specialist network
/// per stem, each contributing only its own stem), the single htdemucs network, or a legacy export.
///
/// The networks are trained at 44.1 kHz, so audio at any other rate is resampled to 44.1 kHz on the way
/// in and the stems back to the file's rate on the way out.
///
/// GPU acceleration via DirectML (Windows) with automatic CPU fallback. MIT-licensed models.
/// </summary>
public sealed class DemucsOnnxSeparator : IStemSeparator, IDisposable
{
    private const string InputNodeName = "mix";
    private const string SpecInputNodeName = "mag";
    private const string TimeOutputNodeName = "xt";
    private const string SpecOutputNodeName = "x";

    /// <summary>The rate every Demucs v4 network is trained and evaluated at.</summary>
    public const int ModelSampleRate = 44_100;

    /// <summary>Chunk length used when the ONNX graph doesn't declare a fixed sample count
    /// (dynamic input shape). Matches the segment length Demucs models are typically trained/
    /// evaluated on, so quality should match the reference implementation's chunked mode.</summary>
    private const double DefaultSegmentSeconds = 10.0;

    /// <summary>Fraction of each chunk that overlaps its neighbours, stitched back together via
    /// weighted overlap-add. 25% matches the reference Demucs `apply_model` default.</summary>
    private const double OverlapRatio = 0.25;

    private static readonly IReadOnlyDictionary<string, StemType> OutputNodeToStemType =
        new Dictionary<string, StemType>(StringComparer.OrdinalIgnoreCase)
        {
            { "drums",  StemType.Drums  },
            { "bass",   StemType.Bass   },
            { "other",  StemType.Other  },
            { "vocals", StemType.Vocals },
        };

    /// <summary>
    /// Row order of a combined output tensor (1, sources, 2, samples): Demucs's source order, plus guitar
    /// and piano for the 6-stem model (guitar has no <see cref="StemType"/>, so it is not kept).
    /// </summary>
    internal static readonly StemType?[] CombinedSourceOrder = { StemType.Drums, StemType.Bass, StemType.Other, StemType.Vocals, null, StemType.Piano };

    /// <summary>Where a stem comes from in a model's outputs: a named output (Row -1) or a row of a combined one.</summary>
    internal readonly record struct StemSlot(string OutputName, int Row, StemType Stem);

    private readonly DemucsModelManager _modelManager;
    private readonly ILogger<DemucsOnnxSeparator>? _logger;
    private readonly bool _preferCpu;

    // A DI singleton: its sessions are shared by every track being separated (vocal detection, Edit Lab).
    private readonly ExclusiveSessions<InferenceSession> _sessions;

    public string Name => $"Demucs v4 ONNX ({_modelManager.SetName})";

    public bool IsAvailable => _modelManager.IsAvailable
        && SLSKDONET.Services.Platform.HardwareCapabilities.Allows(SLSKDONET.Services.Platform.HardwareFeature.StemSeparation);

    public string ModelTag => _modelManager.ModelTag;

    /// <summary>The execution provider of the last session created ("DirectML", "CPU", …), for tools.</summary>
    public string? ExecutionProvider { get; private set; }

    public DemucsOnnxSeparator() : this(new DemucsModelManager(), null) { }

    public DemucsOnnxSeparator(DemucsModelManager modelManager, ILogger<DemucsOnnxSeparator>? logger = null)
        : this(modelManager, logger, preferCpu: false) { }

    /// <param name="preferCpu">Skip the GPU provider (benchmarks comparing CPU and GPU).</param>
    public DemucsOnnxSeparator(DemucsModelManager modelManager, ILogger<DemucsOnnxSeparator>? logger, bool preferCpu)
    {
        _modelManager = modelManager;
        _logger = logger;
        _preferCpu = preferCpu;
        _sessions = new ExclusiveSessions<InferenceSession>(
            CreateSession,
            ex => ex is OnnxRuntimeException,
            LogCpuFallback,
            idleTimeout: TimeSpan.FromMinutes(2));
    }

    /// <summary>
    /// Only external-STFT Demucs exports (<c>*_ext_stft*.onnx</c>) are DirectML-safe; legacy
    /// internal-STFT exports trigger multi-GB DirectML graph-fusion/shared-VRAM explosions.
    /// </summary>
    internal static bool IsGpuCompatibleModel(string modelPath)
        => Path.GetFileName(modelPath).Contains("_ext_stft", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Loads one model file. A model (and its DirectML/CPU execution provider setup) is expensive to load, so
    /// <see cref="ExclusiveSessions{TSession}"/> keeps the session for the next track.
    /// </summary>
    private (InferenceSession Session, bool OnGpu) CreateSession(string modelPath, bool allowGpu)
    {
        var integrity = _modelManager.CheckIntegrity();
        if (integrity is not (DemucsModelIntegrity.Verified or DemucsModelIntegrity.Unpinned))
            throw new InvalidOperationException(_modelManager.UnusableReason() ?? "Demucs model integrity check failed");
        if (integrity == DemucsModelIntegrity.Unpinned)
            _logger?.LogWarning("Demucs ONNX: loading an unverified model (no checksum pinned), {Path}", modelPath);

        using var sessionOptions = new SessionOptions();
        bool onGpu = false;
        if (_preferCpu || !allowGpu || !IsGpuCompatibleModel(modelPath))
        {
            ExecutionProvider = "CPU";
        }
        else if (SLSKDONET.Services.Platform.OnnxExecutionProviderHelper.TryEnableHardwareProvider(
            sessionOptions, dmlDeviceId: 0, out var provider, out var dmlError, disableDmlGraphFusion: true))
        {
            ExecutionProvider = provider.ToString();
            onGpu = true;
            _logger?.LogInformation("Demucs ONNX: {Provider} (GPU) execution provider enabled.", provider);
        }
        else
        {
            ExecutionProvider = "CPU";
            if (dmlError is not null)
                _logger?.LogWarning(dmlError, "Demucs ONNX: DirectML unavailable, falling back to CPU. Stem separation will be slower.");
            else
                _logger?.LogInformation("Demucs ONNX: using CPU execution provider.");
        }

        return (new InferenceSession(modelPath, sessionOptions), onGpu);
    }

    /// <summary>
    /// The GPU session failed; the CPU runs this model from now on. DirectML can't run the htdemucs exports on
    /// an 8 GB RTX 5060 laptop GPU or its Intel UHD (out of memory in its fused graph; with fusion off a chunk
    /// takes minutes; tested 2026-11-29), and the whole separation used to fail.
    /// </summary>
    private void LogCpuFallback(string modelPath, Exception error) =>
        _logger?.LogWarning(error, "Demucs ONNX: the GPU couldn't run {Model}; using the CPU for it from now on (slower).", Path.GetFileName(modelPath));

    /// <inheritdoc />
    public Task<Dictionary<StemType, string>> SeparateAsync(
        string inputFilePath,
        string outputDirectory,
        CancellationToken cancellationToken = default) =>
        SeparateAsync(inputFilePath, outputDirectory, _modelManager.Files, cancellationToken);

    /// <summary>The htdemucs_ft bag has a network of its own for the vocals: a quarter of the work of all four.</summary>
    public bool CanSeparateVocalsAlone => VocalFiles(_modelManager.Files).Count < _modelManager.Files.Count;

    /// <inheritdoc />
    public Task<Dictionary<StemType, string>> SeparateVocalsAsync(
        string inputFilePath,
        string outputDirectory,
        CancellationToken cancellationToken = default) =>
        SeparateAsync(inputFilePath, outputDirectory, VocalFiles(_modelManager.Files), cancellationToken);

    /// <summary>The model files needed for the vocal stem: the vocal specialist, or every file of a set without one.</summary>
    internal static IReadOnlyList<DemucsModelFile> VocalFiles(IReadOnlyList<DemucsModelFile> files)
    {
        var vocals = files.Where(f => f.Specialist == StemType.Vocals).ToList();
        return vocals.Count > 0 ? vocals : files;
    }

    /// <summary>One sampled chunk from <see cref="SeparateVocalsStridedAsync"/> (44.1 kHz interleaved stereo).</summary>
    public sealed record StridedVocalChunk(double StartSeconds, float[] VocalStereo, float[] MixStereo);

    /// <summary>
    /// V3 Quick Vocal Scan (#674): separates only every <paramref name="chunkStride"/>-th segment (default 3,
    /// ~1/3–1/4 the compute of full separation, zero WAV disk I/O) and returns the vocal &amp; mix stereo chunks
    /// in memory for <see cref="SLSKDONET.Engine.Analysis.VocalActivity.FromStridedChunks"/>.
    /// </summary>
    public async Task<(IReadOnlyList<StridedVocalChunk> Chunks, double TrackDurationSeconds, int TotalChunks)> SeparateVocalsStridedAsync(
        string inputFilePath,
        int chunkStride = 3,
        CancellationToken cancellationToken = default)
    {
        chunkStride = Math.Max(1, chunkStride);
        var hardware = SLSKDONET.Services.Platform.HardwareCapabilities.Current.VerdictFor(SLSKDONET.Services.Platform.HardwareFeature.StemSeparation);
        if (!hardware.IsAllowed)
            throw new InvalidOperationException($"Stem separation is switched off on this PC. {hardware.Reason}");
        if (_modelManager.UnusableReason() is { } reason)
            throw new FileNotFoundException(reason, _modelManager.ModelPath);

        var vocalFile = VocalFiles(_modelManager.Files).First();

        return await Task.Run(() =>
        {
            float[] audio;
            int sampleRate, channels;
            using (var reader = SLSKDONET.Services.Audio.PlayableAudio.Open(inputFilePath, out _))
            {
                sampleRate = reader.WaveFormat.SampleRate;
                channels = reader.WaveFormat.Channels;
                var buf = new float[reader.Length / sizeof(float)];
                int read = reader.Read(buf, 0, buf.Length);
                audio = buf[..read];
            }

            cancellationToken.ThrowIfCancellationRequested();
            float[] stereo = ToStereoInterleaved(audio, audio.Length / Math.Max(1, channels), channels);
            if (sampleRate != ModelSampleRate)
                stereo = ResampleInterleavedStereo(stereo, sampleRate, ModelSampleRate);

            int totalFrames = stereo.Length / 2;
            double durationSec = totalFrames / (double)ModelSampleRate;
            var (vocalSlot, segmentSamples, isExternalStft) = _sessions.Run(vocalFile.Path, session =>
            {
                bool extStft = session.InputMetadata.ContainsKey(SpecInputNodeName)
                    && session.OutputMetadata.ContainsKey(TimeOutputNodeName)
                    && session.OutputMetadata.ContainsKey(SpecOutputNodeName);
                var mapped = extStft
                    ? MapExternalStftOutputs(session.OutputMetadata[TimeOutputNodeName].Dimensions, StemType.Vocals)
                    : MapOutputs(session.OutputMetadata.Select(o => (o.Key, o.Value.Dimensions)).ToList(), StemType.Vocals);
                return (mapped.First(s => s.Stem == StemType.Vocals), ResolveSegmentSamples(session, ModelSampleRate, totalFrames), extStft);
            }, cancellationToken);

            int totalChunks = Math.Max(1, (int)Math.Ceiling(totalFrames / (double)segmentSamples));
            var sampled = new List<StridedVocalChunk>();
            float[]? reconL = isExternalStft ? new float[segmentSamples] : null;
            float[]? reconR = isExternalStft ? new float[segmentSamples] : null;

            for (int chunkIdx = 0; chunkIdx < totalChunks; chunkIdx += chunkStride)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int start = chunkIdx * segmentSamples;
                int chunkLen = Math.Min(segmentSamples, totalFrames - start);
                if (chunkLen < ModelSampleRate) break; // skip tiny <1 s trailing fragment

                var chunkTensor = new DenseTensor<float>(new[] { 1, 2, segmentSamples });
                var mixChunk = new float[chunkLen * 2];
                for (int i = 0; i < chunkLen; i++)
                {
                    int srcIdx = (start + i) * 2;
                    float l = stereo[srcIdx];
                    float r = stereo[srcIdx + 1];
                    chunkTensor[0, 0, i] = l;
                    chunkTensor[0, 1, i] = r;
                    mixChunk[i * 2] = l;
                    mixChunk[i * 2 + 1] = r;
                }

                var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor(InputNodeName, chunkTensor) };
                if (isExternalStft)
                    inputs.Add(NamedOnnxValue.CreateFromTensor(SpecInputNodeName, DemucsStft.ComputeSpectrogram(chunkTensor, segmentSamples)));

                var vocalChunk = new float[chunkLen * 2];
                _sessions.Run(vocalFile.Path, session =>
                {
                    using var results = session.Run(inputs);
                    if (isExternalStft)
                    {
                        var xt = results.First(r => r.Name == TimeOutputNodeName).AsTensor<float>();
                        var x = results.First(r => r.Name == SpecOutputNodeName).AsTensor<float>();
                        DemucsStft.ReconstructStem(x, xt, vocalSlot.Row, segmentSamples, chunkLen, reconL!, reconR!);
                        for (int i = 0; i < chunkLen; i++)
                        {
                            vocalChunk[i * 2] = reconL![i];
                            vocalChunk[i * 2 + 1] = reconR![i];
                        }
                    }
                    else
                    {
                        var outTensor = results.First(r => r.Name == vocalSlot.OutputName).AsTensor<float>();
                        for (int i = 0; i < chunkLen; i++)
                        {
                            vocalChunk[i * 2] = vocalSlot.Row < 0 ? outTensor[0, 0, i] : outTensor[0, vocalSlot.Row, 0, i];
                            vocalChunk[i * 2 + 1] = vocalSlot.Row < 0 ? outTensor[0, 1, i] : outTensor[0, vocalSlot.Row, 1, i];
                        }
                    }
                    return true;
                }, cancellationToken);

                sampled.Add(new StridedVocalChunk(start / (double)ModelSampleRate, vocalChunk, mixChunk));
            }

            return ((IReadOnlyList<StridedVocalChunk>)sampled, durationSec, totalChunks);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Dictionary<StemType, string>> SeparateAsync(
        string inputFilePath,
        string outputDirectory,
        IReadOnlyList<DemucsModelFile> files,
        CancellationToken cancellationToken)
    {
        var hardware = SLSKDONET.Services.Platform.HardwareCapabilities.Current.VerdictFor(SLSKDONET.Services.Platform.HardwareFeature.StemSeparation);
        if (!hardware.IsAllowed)
            throw new InvalidOperationException($"Stem separation is switched off on this PC. {hardware.Reason}");

        // Integrity first (#319): a file that doesn't match the pinned checksum is never loaded.
        if (_modelManager.UnusableReason() is { } reason)
        {
            _logger?.LogWarning("Demucs ONNX: {Reason}", reason);
            throw new FileNotFoundException(reason, _modelManager.ModelPath);
        }

        return await Task.Run(
            () => SeparateInternal(inputFilePath, outputDirectory, files, cancellationToken),
            cancellationToken).ConfigureAwait(false);
    }

    // ──────────────────────────────────── core inference ──────────────────

    private Dictionary<StemType, string> SeparateInternal(
        string inputPath,
        string outputDir,
        IReadOnlyList<DemucsModelFile> files,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(outputDir);

        // ── 1. Load audio as interleaved stereo at the model's rate ──────
        float[] audio;
        int sampleRate, channels;

        using (var reader = SLSKDONET.Services.Audio.PlayableAudio.Open(inputPath, out _)) // AIFF-C/Opus/odd FLAC: ffmpeg-decoded copy
        {
            sampleRate  = reader.WaveFormat.SampleRate;
            channels    = reader.WaveFormat.Channels;
            var buf     = new float[reader.Length / sizeof(float)];
            int read    = reader.Read(buf, 0, buf.Length);
            audio       = buf[..read];
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Demucs ONNX input shape is [1, 2, samples]; the networks only know 44.1 kHz.
        float[] stereo = ToStereoInterleaved(audio, audio.Length / Math.Max(1, channels), channels);
        if (sampleRate != ModelSampleRate)
            stereo = ResampleInterleavedStereo(stereo, sampleRate, ModelSampleRate);

        // ── 2. Run every model file of the set ─────────────────────────────
        var stems = new Dictionary<StemType, float[]>();
        foreach (var file in files)
        {
            foreach (var (stem, buffer) in RunModel(file, stereo, cancellationToken))
                stems[stem] = buffer;
        }

        if (stems.Count == 0)
            throw new InvalidOperationException("The stem separation model produced no stems. Nothing was written.");

        cancellationToken.ThrowIfCancellationRequested();

        // ── 3. Write stems to WAV at the file's own rate ────────────────────
        var stemFiles = new Dictionary<StemType, string>();
        foreach (var (stemType, modelRateBuf) in stems)
        {
            var buf = sampleRate == ModelSampleRate ? modelRateBuf : ResampleInterleavedStereo(modelRateBuf, ModelSampleRate, sampleRate);
            string path = Path.Combine(outputDir, $"{stemType.ToString().ToLowerInvariant()}.wav");
            using var writer = new NAudio.Wave.WaveFileWriter(
                path, new NAudio.Wave.WaveFormat(sampleRate, 2));
            writer.WriteSamples(buf, 0, buf.Length);

            stemFiles[stemType] = path;
        }

        return stemFiles;
    }

    /// <summary>Chunked inference of one model file with weighted overlap-add; returns its stems (interleaved stereo).</summary>
    private Dictionary<StemType, float[]> RunModel(DemucsModelFile file, float[] stereo, CancellationToken cancellationToken)
    {
        // Running the whole track through in one shot doesn't match how Demucs models are
        // trained/evaluated (fixed-length segments) and scales memory with track length.
        // Chunk into overlapping segments, run each through the model, and stitch the results
        // back together with a tapered window so chunk boundaries don't produce audible seams.
        int totalFrames = stereo.Length / 2;
        var (slots, segmentSamples, isExternalStft) = _sessions.Run(file.Path, session =>
        {
            bool extStft = session.InputMetadata.ContainsKey(SpecInputNodeName)
                && session.OutputMetadata.ContainsKey(TimeOutputNodeName)
                && session.OutputMetadata.ContainsKey(SpecOutputNodeName);
            var mappedSlots = extStft
                ? MapExternalStftOutputs(session.OutputMetadata[TimeOutputNodeName].Dimensions, file.Specialist)
                : MapOutputs(session.OutputMetadata.Select(o => (o.Key, o.Value.Dimensions)).ToList(), file.Specialist);
            return (mappedSlots, ResolveSegmentSamples(session, ModelSampleRate, totalFrames), extStft);
        }, cancellationToken);
        int overlapSamples = segmentSamples >= totalFrames ? 0 : Math.Max(1, (int)(segmentSamples * OverlapRatio));
        int strideSamples  = Math.Max(1, segmentSamples - overlapSamples);
        float[] window     = BuildOverlapWindow(segmentSamples);

        var outputs = slots.Select(s => s.Stem).Distinct().ToDictionary(s => s, _ => new float[totalFrames * 2]);
        var weightAccum = new float[totalFrames];
        float[]? reconLeft = isExternalStft ? new float[segmentSamples] : null;
        float[]? reconRight = isExternalStft ? new float[segmentSamples] : null;

        _logger?.LogDebug(
            "Demucs ONNX: {Model}: separating {Frames} samples in {SegmentSamples}-sample chunks (stride {Stride}, overlap {Overlap}, externalStft={ExtStft}).",
            Path.GetFileName(file.Path), totalFrames, segmentSamples, strideSamples, overlapSamples, isExternalStft);

        for (int start = 0; start < totalFrames; start += strideSamples)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int chunkLen = Math.Min(segmentSamples, totalFrames - start);

            var chunkTensor = new DenseTensor<float>(new[] { 1, 2, segmentSamples });
            for (int i = 0; i < chunkLen; i++)
            {
                int srcIdx = (start + i) * 2;
                chunkTensor[0, 0, i] = stereo[srcIdx];
                chunkTensor[0, 1, i] = stereo[srcIdx + 1];
            }
            // Remaining [chunkLen, segmentSamples) — only on the final, shorter chunk — stays
            // zero-padded (DenseTensor default), trimmed back out when writing results below.

            var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor(InputNodeName, chunkTensor) };
            if (isExternalStft)
            {
                var magTensor = DemucsStft.ComputeSpectrogram(chunkTensor, segmentSamples);
                inputs.Add(NamedOnnxValue.CreateFromTensor(SpecInputNodeName, magTensor));
            }

            int chunkStart = start;
            try
            {
                _sessions.Run(file.Path, session =>
                {
                    using var results = session.Run(inputs);
                    AddChunk(results, chunkStart, chunkLen);
                    return true;
                }, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogError(ex, "Demucs ONNX: inference failed on chunk at sample {Start}.", start);
                throw;
            }

            for (int i = 0; i < chunkLen; i++)
            {
                weightAccum[start + i] += window[i];
            }

            if (start + segmentSamples >= totalFrames) break;
        }

        // Normalise: divide every sample by the total window weight applied to it, so
        // overlapping regions (summed from 2+ chunks) return to unity gain.
        foreach (var buf in outputs.Values)
        {
            for (int frame = 0; frame < totalFrames; frame++)
            {
                float w = weightAccum[frame];
                if (w <= 0f) continue;
                buf[frame * 2]     /= w;
                buf[frame * 2 + 1] /= w;
            }
        }

        return outputs;

        void AddChunk(IReadOnlyCollection<DisposableNamedOnnxValue> results, int start, int chunkLen)
        {
            if (isExternalStft)
            {
                var xtTensor = results.First(r => r.Name == TimeOutputNodeName).AsTensor<float>();
                var xTensor = results.First(r => r.Name == SpecOutputNodeName).AsTensor<float>();
                foreach (var slot in slots)
                {
                    DemucsStft.ReconstructStem(xTensor, xtTensor, slot.Row, segmentSamples, chunkLen, reconLeft!, reconRight!);
                    var destBuf = outputs[slot.Stem];
                    for (int i = 0; i < chunkLen; i++)
                    {
                        float w = window[i];
                        int destIdx = (start + i) * 2;
                        destBuf[destIdx]     += reconLeft![i] * w;
                        destBuf[destIdx + 1] += reconRight![i] * w;
                    }
                }
                return;
            }

            foreach (var slot in slots)
            {
                var outTensor = results.First(r => r.Name == slot.OutputName).AsTensor<float>();
                var destBuf   = outputs[slot.Stem];

                for (int i = 0; i < chunkLen; i++)
                {
                    float w = window[i];
                    int destIdx = (start + i) * 2;
                    if (slot.Row < 0)
                    {
                        destBuf[destIdx]     += outTensor[0, 0, i] * w;
                        destBuf[destIdx + 1] += outTensor[0, 1, i] * w;
                    }
                    else
                    {
                        destBuf[destIdx]     += outTensor[0, slot.Row, 0, i] * w;
                        destBuf[destIdx + 1] += outTensor[0, slot.Row, 1, i] * w;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Which stems a model's outputs carry: named outputs ("drums", "vocals", … each (1, 2, samples)), or one
    /// combined output (1, sources, 2, samples) in <see cref="CombinedSourceOrder"/>. A specialist keeps only
    /// its own stem. Throws when nothing is recognised: a model with unknown outputs used to write silent stems.
    /// </summary>
    internal static List<StemSlot> MapOutputs(IReadOnlyList<(string Name, int[] Dims)> outputs, StemType? specialist)
    {
        var slots = new List<StemSlot>();
        foreach (var (name, dims) in outputs)
        {
            if (OutputNodeToStemType.TryGetValue(name, out var named))
            {
                slots.Add(new StemSlot(name, -1, named));
            }
            else if (dims.Length == 4)
            {
                int sources = dims[1] > 0 ? dims[1] : 4;
                for (int row = 0; row < Math.Min(sources, CombinedSourceOrder.Length); row++)
                    if (CombinedSourceOrder[row] is { } stem)
                        slots.Add(new StemSlot(name, row, stem));
            }
        }

        if (specialist is { } own)
            slots = slots.Where(s => s.Stem == own).ToList();

        if (slots.Count == 0)
            throw new InvalidOperationException(
                "The stem separation model's outputs aren't recognised ("
                + string.Join(", ", outputs.Select(o => $"{o.Name}[{string.Join("x", o.Dims)}]")) + ")"
                + (specialist is { } wanted ? $" for its {wanted} stem" : "") + ".");
        return slots;
    }

    /// <summary>Maps the combined <c>xt</c> output <c>(1, sources, 2, samples)</c> of an external-STFT HTDemucs export.</summary>
    internal static List<StemSlot> MapExternalStftOutputs(int[] xtDims, StemType? specialist)
    {
        var slots = new List<StemSlot>();
        int sources = xtDims.Length >= 2 && xtDims[1] > 0 ? xtDims[1] : 4;
        for (int row = 0; row < Math.Min(sources, CombinedSourceOrder.Length); row++)
        {
            if (CombinedSourceOrder[row] is { } stem)
                slots.Add(new StemSlot(TimeOutputNodeName, row, stem));
        }
        if (specialist is { } own)
            slots = slots.Where(s => s.Stem == own).ToList();
        return slots;
    }

    /// <summary>Resamples interleaved stereo with the offset-safe WDL resampler; the length scales with the rate.</summary>
    internal static float[] ResampleInterleavedStereo(float[] stereo, int fromRate, int toRate)
    {
        if (fromRate == toRate) return stereo;
        var resampler = OffsetSafeResampler.Create(new InterleavedArraySampleProvider(stereo, fromRate), toRate);
        long expectedFrames = (long)Math.Round(stereo.Length / 2.0 * toRate / fromRate);
        var result = new float[expectedFrames * 2];
        int written = 0;
        var block = new float[8192];
        while (written < result.Length)
        {
            int read = resampler.Read(block, 0, Math.Min(block.Length, result.Length - written));
            if (read <= 0) break;
            Array.Copy(block, 0, result, written, read);
            written += read;
        }
        return result; // a shortfall at the very end (the resampler's tail) stays silent: well under a millisecond
    }

    /// <summary>Interleaved stereo float array as a sample provider (input to the resampler).</summary>
    private sealed class InterleavedArraySampleProvider : NAudio.Wave.ISampleProvider
    {
        private readonly float[] _samples;
        private int _position;

        public InterleavedArraySampleProvider(float[] samples, int rate)
        {
            _samples = samples;
            WaveFormat = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
        }

        public NAudio.Wave.WaveFormat WaveFormat { get; }

        public int Read(float[] buffer, int offset, int count)
        {
            int n = Math.Min(count, _samples.Length - _position);
            if (n <= 0) return 0;
            Array.Copy(_samples, _position, buffer, offset, n);
            _position += n;
            return n;
        }
    }

    /// <summary>
    /// Determines the chunk length (in samples) to feed the model per inference call.
    /// If the ONNX graph declares a fixed (non-dynamic) sample dimension for "mix", that
    /// exact size must be used — the graph won't accept anything else. Otherwise falls back
    /// to <see cref="DefaultSegmentSeconds"/>, capped to the track length for short tracks
    /// (so a 30-second track doesn't get padded out to a full 10s+ chunk boundary needlessly).
    /// </summary>
    internal static int ResolveSegmentSamples(InferenceSession session, int sampleRate, int totalFrames)
    {
        session.InputMetadata.TryGetValue(InputNodeName, out var meta);
        return ResolveSegmentSamplesCore(meta?.Dimensions, sampleRate, totalFrames);
    }

    /// <summary>ONNX-Runtime-free core of <see cref="ResolveSegmentSamples"/>, split out so the
    /// decision logic is unit-testable without needing a real loaded model.</summary>
    internal static int ResolveSegmentSamplesCore(int[]? declaredDimensions, int sampleRate, int totalFrames)
    {
        if (declaredDimensions is { Length: 3 } dims && dims[2] > 0)
        {
            return dims[2];
        }

        int defaultSegment = Math.Max(1, (int)(DefaultSegmentSeconds * sampleRate));
        return Math.Max(1, Math.Min(defaultSegment, Math.Max(totalFrames, 1)));
    }

    /// <summary>
    /// Triangular taper (the weight Demucs's reference apply_model uses) for each chunk's contribution
    /// during overlap-add — a Hann taper measured 27 dB from the PyTorch output — floored well above zero so the final per-sample normalisation never divides by ~0 at the
    /// very start/end of the track (where only one chunk contributes).
    /// </summary>
    internal static float[] BuildOverlapWindow(int length)
    {
        var window = new float[length];
        if (length <= 1)
        {
            if (length == 1) window[0] = 1f;
            return window;
        }

        // Demucs's own apply_model weight: a triangle over the whole segment (1 … n/2 … 1), peak 1.
        int half = length / 2;
        for (int i = 0; i < length; i++)
        {
            double triangle = i < half ? (i + 1) / (double)half : (length - i) / (double)(length - half);
            window[i] = (float)Math.Max(triangle, 0.01);
        }

        return window;
    }

    // ──────────────────────────────────── helpers ─────────────────────────

    /// <summary>Converts mono or existing stereo buffer to interleaved stereo float[].</summary>
    private static float[] ToStereoInterleaved(float[] audio, int frames, int channels)
    {
        if (channels == 2) return audio;

        // Mono → duplicate to both channels; more than two channels → the first two.
        var stereo = new float[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            stereo[i * 2]     = audio[i * channels];
            stereo[i * 2 + 1] = audio[i * channels + (channels > 1 ? 1 : 0)];
        }
        return stereo;
    }

    public void Dispose() => _sessions.Dispose();
}
