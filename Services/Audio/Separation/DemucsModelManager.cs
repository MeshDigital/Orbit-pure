using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using SLSKDONET.Models.Stem;

namespace SLSKDONET.Services.Audio.Separation;

/// <summary>Whether the Demucs model on disk is the file ORBIT expects (#319).</summary>
public enum DemucsModelIntegrity
{
    /// <summary>No model file.</summary>
    Missing,
    /// <summary>Every file's SHA-256 equals the checksum pinned for it.</summary>
    Verified,
    /// <summary>No checksum is pinned for the file: it is used, and its hash is logged so it can be pinned.</summary>
    Unpinned,
    /// <summary>A checksum is pinned and the file differs (corrupt or replaced): it is never loaded.</summary>
    Mismatch,
}

/// <summary>
/// One ONNX file of a Demucs model set. <paramref name="Specialist"/> is set for a member of the
/// <c>htdemucs_ft</c> bag: each of its four networks is trained for one stem, and only that stem is
/// taken from it (its other outputs are weak by-products).
/// </summary>
public sealed record DemucsModelFile(string Path, StemType? Specialist = null);

/// <summary>
/// Resolves the Demucs ONNX model set, checks every file against a pinned SHA-256 (#319), and provides
/// the model tag the stem cache uses for invalidation.
/// <para>
/// Three layouts are recognised, best first, in the bundled folder and then the user folder:
/// <list type="bullet">
/// <item><b>htdemucs_ft</b>: four specialists, <c>htdemucs_ft_{drums,bass,other,vocals}.onnx</c>, best
/// separation, four times the compute of one model.</item>
/// <item><b>htdemucs</b>: one 4-stem network, <c>htdemucs.onnx</c>.</item>
/// <item><b>demucs-4s</b>: a user-placed legacy export, <c>demucs-4s.onnx</c> (no published file, unpinned).</item>
/// </list>
/// The htdemucs files are the ONNX exports published as StemSplitio/htdemucs-ft-onnx and
/// StemSplitio/htdemucs-onnx on Hugging Face (MIT); their hashes are pinned in <see cref="KnownSha256"/>, so
/// a different file under one of those names is refused, exactly like the pinned FFmpeg download.
/// </para>
/// </summary>
public sealed class DemucsModelManager
{
    /// <summary>File name for the legacy, user-placed Demucs v4 ONNX 4-stem model.</summary>
    public const string ModelFileName = "demucs-4s.onnx";

    /// <summary>File name for the single-network htdemucs export.</summary>
    public const string HtDemucsFileName = "htdemucs.onnx";

    /// <summary>File name for the external-STFT GPU-accelerated single-network htdemucs export (~166 MB, #677).</summary>
    public const string HtDemucsExtStftFileName = "htdemucs_ext_stft.onnx";

    /// <summary>The external-STFT GPU-accelerated htdemucs_ft bag (#677).</summary>
    public static readonly IReadOnlyList<(StemType Stem, string FileName)> HtDemucsFtExtStftFiles = new[]
    {
        (StemType.Drums, "htdemucs_ft_drums_ext_stft.onnx"),
        (StemType.Bass, "htdemucs_ft_bass_ext_stft.onnx"),
        (StemType.Other, "htdemucs_ft_other_ext_stft.onnx"),
        (StemType.Vocals, "htdemucs_ft_vocals_ext_stft.onnx"),
    };

    /// <summary>The htdemucs_ft bag, one specialist file per stem.</summary>
    public static readonly IReadOnlyList<(StemType Stem, string FileName)> HtDemucsFtFiles = new[]
    {
        (StemType.Drums, "htdemucs_ft_drums.onnx"),
        (StemType.Bass, "htdemucs_ft_bass.onnx"),
        (StemType.Other, "htdemucs_ft_other.onnx"),
        (StemType.Vocals, "htdemucs_ft_vocals.onnx"),
    };

    /// <summary>
    /// SHA-256 of the published files ORBIT accepts under these names (downloaded and checked 2026-11-29).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> KnownSha256 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["htdemucs_ft_drums.onnx"] = "F76B68AF36066E38885B369299B5032A861038F9B49DA5AA6CF1C31CFA69CF27",
        ["htdemucs_ft_bass.onnx"] = "2A74D9283FC2336FCC58D50F87A7080AFF57AEA372F65CFE3F0211EA1FF16182",
        ["htdemucs_ft_other.onnx"] = "90E11806C1BB558CA9D9C7E909D28A2854F7F217982E90482DBED6442513DAAD",
        ["htdemucs_ft_vocals.onnx"] = "8C5D5E2DA1F27050240BB80236673307EE3B40D4B064066D9350F4D64BFD544D",
        ["htdemucs.onnx"] = "68D0BF16428EF66E692CDFF8A9CCF28F1EF3F69440D57E58605A4CC55FCC5E74",
        ["htdemucs_ext_stft.onnx"] = "90D6BFC061E066B060E875A22721993419E67B89FAAA2976D30C576F4778FEF1",
    };

    /// <summary>Pin for the legacy <see cref="ModelFileName"/>; none was ever published.</summary>
    public static readonly string? PinnedSha256 = null;

    private readonly IReadOnlyList<DemucsModelFile>? _fixedFiles;
    private readonly IReadOnlyList<string>? _folders;
    private readonly string? _expectedSha256;
    private readonly object _hashGate = new();
    private readonly Dictionary<string, (string Hash, DateTime Stamp)> _hashes = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="customModelPath">One model file to use instead of the resolved set (tests, tools).</param>
    /// <param name="expectedSha256">Overrides the pinned checksum for <paramref name="customModelPath"/> (tests).</param>
    public DemucsModelManager(string? customModelPath = null, string? expectedSha256 = null)
    {
        _fixedFiles = customModelPath is null ? null : new[] { new DemucsModelFile(customModelPath) };
        _expectedSha256 = expectedSha256;
    }

    /// <summary>An explicit model set (tools and benchmarks).</summary>
    public DemucsModelManager(IReadOnlyList<DemucsModelFile> files)
    {
        if (files.Count == 0) throw new ArgumentException("A model set needs at least one file.", nameof(files));
        _fixedFiles = files;
    }

    /// <summary>Looks for the model set in <paramref name="folders"/> (tests).</summary>
    internal static DemucsModelManager InFolders(params string[] folders) => new(folders, marker: true);

    private DemucsModelManager(IReadOnlyList<string> folders, bool marker) => _folders = folders;

    /// <summary>
    /// The files that make up the model set, in the order they are run. Looked up each time: a model downloaded
    /// from Settings → Advanced → Components is used straight away (it used to take a restart).
    /// </summary>
    public IReadOnlyList<DemucsModelFile> Files => _fixedFiles ?? (_folders is null ? ResolveDefaultSet() : ResolveSet(_folders));

    /// <summary>"htdemucs_ft" for the bag, otherwise the single file's name ("htdemucs", "demucs-4s", …).</summary>
    public string SetName => NameOf(Files);

    private static string NameOf(IReadOnlyList<DemucsModelFile> files) =>
        files.Count == HtDemucsFtExtStftFiles.Count && files.All(f => f.Specialist is not null && Path.GetFileName(f.Path).Contains("_ext_stft", StringComparison.OrdinalIgnoreCase)) ? "htdemucs_ft_ext_stft"
        : files.Count == HtDemucsFtFiles.Count && files.All(f => f.Specialist is not null) ? "htdemucs_ft"
        : files.Count == 1 ? Path.GetFileNameWithoutExtension(files[0].Path)
        : "demucs";

    /// <summary>Path of the (first) model file, for messages.</summary>
    public string ModelPath => Files[0].Path;

    /// <summary>True if every model file exists on disk (they may still fail <see cref="CheckIntegrity"/>).</summary>
    public bool IsAvailable => Files.All(f => File.Exists(f.Path));

    /// <summary>True when the model exists and is not a known mismatch: safe to load.</summary>
    public bool IsUsable => CheckIntegrity() is DemucsModelIntegrity.Verified or DemucsModelIntegrity.Unpinned;

    /// <summary>Full SHA-256 of the (first) model file (hex, upper case), cached until the file changes; null when missing.</summary>
    public string? Sha256 => HashOf(Files[0].Path);

    /// <summary>Compares every file with the checksum pinned for it.</summary>
    public DemucsModelIntegrity CheckIntegrity()
    {
        var result = DemucsModelIntegrity.Verified;
        foreach (var file in Files)
        {
            if (HashOf(file.Path) is not { } actual) return DemucsModelIntegrity.Missing;
            var expected = ExpectedHashFor(file.Path);
            if (string.IsNullOrWhiteSpace(expected)) { result = DemucsModelIntegrity.Unpinned; continue; }
            if (!string.Equals(actual, expected.Trim(), StringComparison.OrdinalIgnoreCase)) return DemucsModelIntegrity.Mismatch;
        }
        return result;
    }

    /// <summary>What to tell the user when the model can't be used, or null when it can.</summary>
    public string? UnusableReason() => CheckIntegrity() switch
    {
        DemucsModelIntegrity.Missing =>
            "The stem separation model isn't installed. Download it in Settings → Advanced → Components (Stem separation).",
        DemucsModelIntegrity.Mismatch =>
            $"A stem separation model file in {Path.GetDirectoryName(ModelPath)} doesn't match the expected file (it may be corrupt or replaced), so it was not loaded. Download it again.",
        _ => null,
    };

    /// <summary>
    /// Short stable tag for the stem cache: the set name plus the first 8 hex chars of the file's SHA-256 (for
    /// a multi-file set, of the hash of all files' hashes), so replacing any file invalidates cached stems.
    /// "demucs-4s-missing" when the model isn't there.
    /// </summary>
    public string ModelTag
    {
        get
        {
            var files = Files;
            var hashes = files.Select(f => HashOf(f.Path)).ToList();
            if (hashes.Any(h => h is null)) return "demucs-4s-missing";
            var combined = hashes.Count == 1
                ? hashes[0]!
                : Convert.ToHexString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(string.Join("|", hashes))));
            return NameOf(files) + "-" + combined[..8].ToLowerInvariant();
        }
    }

    /// <summary>The user-writable folder where the model is expected when it isn't bundled (read-only path lookup; does not create the folder).</summary>
    public static string GetUserModelDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Antigravity", "Models");

    private string? ExpectedHashFor(string path)
    {
        if (_expectedSha256 is not null) return _expectedSha256;
        var name = Path.GetFileName(path);
        if (KnownSha256.TryGetValue(name, out var known)) return known;
        return string.Equals(name, ModelFileName, StringComparison.OrdinalIgnoreCase) ? PinnedSha256 : null;
    }

    private string? HashOf(string path)
    {
        if (!File.Exists(path)) return null;
        lock (_hashGate)
        {
            var stamp = File.GetLastWriteTimeUtc(path);
            if (_hashes.TryGetValue(path, out var cached) && cached.Stamp == stamp) return cached.Hash;
            using var stream = File.OpenRead(path);
            var hash = Convert.ToHexString(SHA256.HashData(stream));
            _hashes[path] = (hash, stamp);
            return hash;
        }
    }

    /// <summary>The best complete set found in <paramref name="folders"/> (in order), else the legacy file's preferred path.</summary>
    internal static IReadOnlyList<DemucsModelFile> ResolveSet(IReadOnlyList<string> folders)
    {
        // Prefer external-STFT GPU-accelerated exports (#677: ~166 MB, 5.6x faster on DirectML) when present.
        foreach (var dir in folders)
        {
            var extBag = HtDemucsFtExtStftFiles.Select(f => new DemucsModelFile(Path.Combine(dir, f.FileName), f.Stem)).ToList();
            if (extBag.All(f => File.Exists(f.Path))) return extBag;
        }
        foreach (var dir in folders)
        {
            var extSingle = Path.Combine(dir, HtDemucsExtStftFileName);
            if (File.Exists(extSingle)) return new[] { new DemucsModelFile(extSingle) };
        }
        foreach (var dir in folders)
        {
            var bag = HtDemucsFtFiles.Select(f => new DemucsModelFile(Path.Combine(dir, f.FileName), f.Stem)).ToList();
            if (bag.All(f => File.Exists(f.Path))) return bag;
        }
        foreach (var dir in folders)
        {
            var single = Path.Combine(dir, HtDemucsFileName);
            if (File.Exists(single)) return new[] { new DemucsModelFile(single) };
        }
        foreach (var dir in folders)
        {
            var legacy = Path.Combine(dir, ModelFileName);
            if (File.Exists(legacy)) return new[] { new DemucsModelFile(legacy) };
        }
        // The preferred location even if nothing is there yet.
        return new[] { new DemucsModelFile(Path.Combine(folders[^1], ModelFileName)) };
    }

    private static IReadOnlyList<DemucsModelFile> ResolveDefaultSet() => ResolveSet(new[]
    {
        // 1. Bundled in the Tools directory (ships with the application), 2. downloaded from Settings →
        // Components (%LocalAppData%\ORBIT\models), 3. placed by hand in the legacy user folder.
        Path.Combine(AppContext.BaseDirectory, "Tools", "Essentia", "models"),
        SLSKDONET.Services.Components.ComponentCatalog.ModelsDirectory,
        GetUserModelDirectory(),
    });
}
