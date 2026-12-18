using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SLSKDONET.Data;
using SLSKDONET.Services.Audio.Separation;
using SLSKDONET.Services.Platform;

namespace SLSKDONET.Services.Components;

/// <summary>Downloaded on request, or shipped inside the installer.</summary>
public enum ComponentKind { Download, Bundled }

/// <summary>
/// One file of a component: fetched from <see cref="Url"/>, checked against <see cref="Sha256"/> and
/// <see cref="SizeBytes"/> before it is used, then saved as <see cref="TargetFileName"/>. For an archive,
/// <see cref="ArchiveEntry"/> names the one file taken out of it (.zip or .tar.gz).
/// </summary>
public sealed record ComponentDownload(string Url, string Sha256, long SizeBytes, string TargetFileName, string? ArchiveEntry = null, bool Executable = false);

/// <summary>Something ORBIT needs for a feature: what it is, what it unlocks, and how to get it.</summary>
public sealed class ComponentDefinition
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    /// <summary>What it does, one line.</summary>
    public required string Purpose { get; init; }
    /// <summary>The features that need it.</summary>
    public required string Unlocks { get; init; }
    /// <summary>Who publishes it, version and licence.</summary>
    public required string Source { get; init; }
    public required ComponentKind Kind { get; init; }
    /// <summary>Rough time to use it, e.g. per track (null when it doesn't apply).</summary>
    public string? Estimate { get; init; }
    /// <summary>Where downloads are saved (ORBIT's own folder, never a system one).</summary>
    public string? InstallDirectory { get; init; }
    /// <summary>Files for THIS platform; empty when it can't be downloaded here.</summary>
    public IReadOnlyList<ComponentDownload> Downloads { get; init; } = Array.Empty<ComponentDownload>();
    /// <summary>Loaded once per run, so a download only takes effect after ORBIT restarts.</summary>
    public bool RestartToUse { get; init; }
    /// <summary>Core/high-value components highlighted under Recommended in Setup and Settings.</summary>
    public bool IsRecommended { get; init; }
    /// <summary>A component with its own installer (FFmpeg); used instead of <see cref="Downloads"/>.</summary>
    public Func<IProgress<double>?, CancellationToken, Task<(bool Ok, string Message)>>? CustomInstall { get; init; }
    /// <summary>Download size shown when <see cref="CustomInstall"/> is used.</summary>
    public long CustomSizeBytes { get; init; }
    /// <summary>True when the component is usable (found anywhere, not only in ORBIT's folder).</summary>
    public required Func<bool> IsPresent { get; init; }
    /// <summary>What to do when it can't be downloaded on this platform, or a bundled file is missing.</summary>
    public string? ManualHint { get; init; }

    public bool CanDownload => CustomInstall != null || Downloads.Count > 0;
    public long DownloadBytes => CustomInstall != null ? CustomSizeBytes : Downloads.Sum(d => d.SizeBytes);
    /// <summary>Only files ORBIT downloaded into its own folder can be removed again.</summary>
    public bool CanRemove => Kind == ComponentKind.Download && CustomInstall == null && InstallDirectory != null
        && Downloads.Any(d => File.Exists(Path.Combine(InstallDirectory, d.TargetFileName)));
}

/// <summary>
/// Every external dependency ORBIT uses, for the Components list in Settings and the setup wizard.
/// Downloads are pinned to a SHA-256 checked before anything is used, and land in ORBIT's own folder
/// (<see cref="ManagedRoot"/>), never a system folder: no admin rights, removable from the same list.
/// </summary>
public static class ComponentCatalog
{
    /// <summary>%LocalAppData%\ORBIT (local, not roaming: some components are over a gigabyte).</summary>
    public static string ManagedRoot => Path.Combine(OrbitPaths.LocalRoot, "ORBIT");
    public static string ModelsDirectory => Path.Combine(ManagedRoot, "models");
    public static string ChromaprintDirectory => Path.Combine(ManagedRoot, "tools", "chromaprint");

    /// <summary>
    /// Optional ORBIT-hosted model downloads (hashes taken from published assets).
    /// </summary>
    internal const string OrbitAssetsBase = "https://github.com/MeshDigital/Orbit-pure/releases/download/models-2026-11-30/";
    internal const string OrbitAssets20261207Base = "https://github.com/MeshDigital/Orbit-pure/releases/download/models-2026-12-07/";

    private static ComponentDownload OrbitAsset(string file, long size, string sha, bool executable = false) =>
        new(OrbitAssetsBase + file, sha, size, file, Executable: executable);

    private static ComponentDownload OrbitAsset20261207(string file, long size, string sha) =>
        new(OrbitAssets20261207Base + file, sha, size, file);

    internal static readonly ComponentDownload CueDetrFile =
        OrbitAsset("cue-detr.onnx", 166_730_503, "0dccc9cccea14a7e1b77aabd672d5659d62b9b2f76ac13e3177e83b6784f3dca");

    internal static readonly ComponentDownload HtDemucsGpuFile =
        OrbitAsset20261207(DemucsModelManager.HtDemucsExtStftFileName, 174_266_642, "90d6bfc061e066b060e875a22721993419e67b89faaa2976d30c576f4778fef1");

    internal static readonly ComponentDownload[] ClapModelFiles =
    {
        OrbitAsset20261207("clap_htsat_audio_fp32.onnx", 117_317_984, "fce1757c6bbf2812c93b378008804ea48b004a15af87a8fb6c03a06b78216192"),
        OrbitAsset20261207("clap_text_prototypes.json", 98_302, "5c4b8b165dfa81489dde3662b3b6137713e09a72109b8a5d0b558f63f168827e"),
    };

    /// <summary>FFmpeg 9.1 for macOS and Linux (martin-riedl.de builds, downloaded and hashed 2026-11-30); Windows uses FfmpegInstallerService.</summary>
    internal static readonly IReadOnlyDictionary<string, ComponentDownload> FfmpegUnix = new Dictionary<string, ComponentDownload>
    {
        ["osx-arm64"] = new("https://ffmpeg.martin-riedl.de/download/macos/arm64/1795207104_9.1/ffmpeg.zip", "1f66e9a690a7f1c9e60b012379f8869c11818d1797f45b21dbb2f2564ba61ae1", 28_623_086, "ffmpeg", "ffmpeg", Executable: true),
        ["osx-x64"] = new("https://ffmpeg.martin-riedl.de/download/macos/amd64/1795212433_9.1/ffmpeg.zip", "35b3d82cccc2c1d644d49d15f5e57eb913a08ef68f798042c90eecec62c51f1e", 34_064_287, "ffmpeg", "ffmpeg", Executable: true),
        ["linux-x64"] = new("https://ffmpeg.martin-riedl.de/download/linux/amd64/1795205506_9.1/ffmpeg.zip", "707d4fa675932cc310e39e1506ac9224049786119689e345fed1c453a8a0896e", 33_573_944, "ffmpeg", "ffmpeg", Executable: true),
        ["linux-arm64"] = new("https://ffmpeg.martin-riedl.de/download/linux/arm64/1795204341_9.1/ffmpeg.zip", "e42242dd20b01cf9fe6cff1902b6e5e72be07c2b551d95abc8f332cdb0ff7d86", 29_002_466, "ffmpeg", "ffmpeg", Executable: true),
    };

    private const string HtDemucsBase = "https://huggingface.co/StemSplitio/";
    private const string ChromaprintBase = "https://github.com/acoustid/chromaprint/releases/download/v1.6.2/";
    private const long DemucsFileBytes = 316_446_953;

    /// <summary>Chromaprint 1.6.2 fpcalc builds (downloaded and hashed 2026-11-29), by runtime id.</summary>
    internal static readonly IReadOnlyDictionary<string, ComponentDownload> Fpcalc = new Dictionary<string, ComponentDownload>
    {
        ["win-x64"] = new(ChromaprintBase + "chromaprint-fpcalc-1.6.2-windows-x86_64.zip", "b74369726676670af3ab0eadff45f960cf969fdf4a87a971ba37eaf8d530e874", 1_817_825, "fpcalc.exe", "chromaprint-fpcalc-1.6.2-windows-x86_64/fpcalc.exe"),
        ["osx-arm64"] = new(ChromaprintBase + "chromaprint-fpcalc-1.6.2-macos-universal.tar.gz", "53d9368f96017fb288d74f6ed4d928f7bbbfb2ff81e69b4ef67b6ceeb217d9b2", 2_698_274, "fpcalc", "chromaprint-fpcalc-1.6.2-macos-universal/fpcalc", Executable: true),
        ["osx-x64"] = new(ChromaprintBase + "chromaprint-fpcalc-1.6.2-macos-universal.tar.gz", "53d9368f96017fb288d74f6ed4d928f7bbbfb2ff81e69b4ef67b6ceeb217d9b2", 2_698_274, "fpcalc", "chromaprint-fpcalc-1.6.2-macos-universal/fpcalc", Executable: true),
        ["linux-x64"] = new(ChromaprintBase + "chromaprint-fpcalc-1.6.2-linux-x86_64.tar.gz", "c968ad4a0821592a79b158fb2e1f46cbe0a22a0a1dbc0743c67d68e75d15d2bb", 2_398_043, "fpcalc", "chromaprint-fpcalc-1.6.2-linux-x86_64/fpcalc", Executable: true),
        ["linux-arm64"] = new(ChromaprintBase + "chromaprint-fpcalc-1.6.2-linux-arm64.tar.gz", "3aa1498126ed272d805bc9d081c77965c9e1e1a0891bb112c13b56ef2ad47bad", 1_408_792, "fpcalc", "chromaprint-fpcalc-1.6.2-linux-arm64/fpcalc", Executable: true),
    };

    private static ComponentDownload Demucs(string repo, string file) =>
        new(HtDemucsBase + repo + "/resolve/main/" + file, DemucsModelManager.KnownSha256[file].ToLowerInvariant(), DemucsFileBytes, file);

    /// <summary>The components for this PC.</summary>
    public static IReadOnlyList<ComponentDefinition> Build(IToolLocator tools, FfmpegInstallerService? ffmpeg, string? baseDirectory = null, string? modelsDirectory = null)
    {
        var baseDir = baseDirectory ?? AppContext.BaseDirectory;
        var modelsDir = modelsDirectory ?? ModelsDirectory;
        var bundledModels = ModelFiles.BundledDirectory(baseDir);
        var legacyModels = ModelFiles.LegacyEssentiaModelsDirectory(baseDir);
        var demucsDirs = modelsDirectory is null
            ? new[] { bundledModels, legacyModels, modelsDir, DemucsModelManager.GetUserModelDirectory() }
            : new[] { bundledModels, legacyModels, modelsDir };
        bool ModelFile(string dir, string name) => File.Exists(Path.Combine(dir, name));
        bool DemucsSet(Func<string, bool> has) => demucsDirs.Any(has);

        var list = new List<ComponentDefinition>
        {
            new()
            {
                Id = "ffmpeg",
                Name = "FFmpeg",
                Purpose = "Decodes and inspects audio files.",
                Unlocks = "Fake-lossless detection, spectral quality checks, duplicate hashing, playing unusual formats",
                Source = tools.CurrentRid.StartsWith("win", StringComparison.Ordinal)
                    ? $"FFmpeg {FfmpegInstallerService.Version}, gyan.dev Windows build (GPL)"
                    : "FFmpeg 9.1, martin-riedl.de build (GPL)",
                Kind = ComponentKind.Download,
                IsRecommended = true,
                InstallDirectory = FfmpegInstallerService.InstallDirectory,
                Downloads = FfmpegUnix.TryGetValue(tools.CurrentRid, out var ff) ? new[] { ff } : Array.Empty<ComponentDownload>(),
                CustomInstall = ffmpeg != null && FfmpegInstallerService.CanAutoInstall
                    ? async (progress, ct) => { var r = await ffmpeg.InstallAsync(progress, ct).ConfigureAwait(false); return (r.Success, r.Message); }
                    : null,
                CustomSizeBytes = FfmpegInstallerService.ExpectedSizeBytes,
                IsPresent = () => tools.IsAvailable(ExternalTool.Ffmpeg),
                ManualHint = FfmpegInstallerService.ManualInstallHint,
            },
            new()
            {
                Id = "stems-gpu",
                Name = "Stem separation · GPU fast",
                Purpose = "GPU-accelerated stem separation (external-STFT HTDemucs for DirectML).",
                Unlocks = "Fast vocal detection and Edit Lab stems (~5.6x faster on GPU; used automatically when installed)",
                Source = "Demucs v4 htdemucs (Meta, MIT); external-STFT ONNX export by ORBIT",
                Estimate = "About 10 seconds per 4-minute track on a GPU",
                Kind = ComponentKind.Download,
                InstallDirectory = modelsDir,
                Downloads = new[] { HtDemucsGpuFile },
                IsPresent = () => DemucsSet(dir => ModelFile(dir, DemucsModelManager.HtDemucsExtStftFileName)),
            },
            new()
            {
                Id = "stems-standard",
                Name = "Stem separation · standard",
                Purpose = "Splits a track into vocals, drums, bass and other.",
                Unlocks = "Vocal detection, Edit Lab stems",
                Source = "Demucs v4 htdemucs (Meta, MIT); ONNX export by StemSplit on Hugging Face",
                Estimate = "About 1 minute per 4-minute track on the processor",
                Kind = ComponentKind.Download,
                InstallDirectory = modelsDir,
                Downloads = new[] { Demucs("htdemucs-onnx", DemucsModelManager.HtDemucsFileName) },
                IsPresent = () => DemucsSet(dir => ModelFile(dir, DemucsModelManager.HtDemucsFileName)),
            },
            new()
            {
                Id = "stems-hq",
                Name = "Stem separation · high quality",
                Purpose = "Four specialist networks, one per stem: cleaner bass, drums and vocals.",
                Unlocks = "Best stems for Edit Lab (used instead of the standard model when installed)",
                Source = "Demucs v4 htdemucs_ft (Meta, MIT); ONNX export by StemSplit on Hugging Face",
                Estimate = "About 4 minutes per 4-minute track on the processor",
                Kind = ComponentKind.Download,
                InstallDirectory = modelsDir,
                Downloads = DemucsModelManager.HtDemucsFtFiles.Select(f => Demucs("htdemucs-ft-onnx", f.FileName)).ToArray(),
                IsPresent = () => DemucsSet(dir => DemucsModelManager.HtDemucsFtFiles.All(f => ModelFile(dir, f.FileName))),
            },
            new()
            {
                Id = "fpcalc",
                Name = "Chromaprint fpcalc",
                Purpose = "Makes audio fingerprints.",
                Unlocks = "AcoustID: names untagged files from their sound (needs a free AcoustID key)",
                Source = "Chromaprint 1.6.2 by AcoustID (open source)",
                Kind = ComponentKind.Download,
                InstallDirectory = ChromaprintDirectory,
                Downloads = Fpcalc.TryGetValue(tools.CurrentRid, out var fp) ? new[] { fp } : Array.Empty<ComponentDownload>(),
                IsPresent = () => tools.IsAvailable(ExternalTool.Fpcalc),
                ManualHint = "No build for this platform: install Chromaprint (fpcalc) with your package manager.",
            },
            new()
            {
                Id = "clap-genre",
                Name = "AI genre, mood & similarity (CLAP)",
                Purpose = "Listens to a track and estimates genre, mood and similar tracks.",
                Unlocks = "Genre and mood bars, similar tracks, the Genre view",
                Source = "LAION CLAP (laion/clap-htsat-unfused, Apache-2.0); audio-only ONNX export by ORBIT",
                Estimate = "Under 1 second per track",
                Kind = ComponentKind.Download,
                IsRecommended = true,
                InstallDirectory = modelsDir,
                Downloads = ClapModelFiles,
                RestartToUse = true,
                IsPresent = () => ClapModelFiles.All(f => ModelFiles.Exists(f.TargetFileName, baseDir, modelsDir)),
            },
            new()
            {
                Id = "cue-detr",
                Name = "AI cue points (CUE-DETR)",
                Purpose = "Suggests cue points the way DJs place them.",
                Unlocks = "AI cue suggestions in Cue Forge and Prep for Mix",
                Source = "CUE-DETR (ETH Zürich DISCO, MIT), converted to ONNX",
                Kind = ComponentKind.Download,
                IsRecommended = true,
                InstallDirectory = modelsDir,
                Downloads = new[] { CueDetrFile },
                RestartToUse = false,
                IsPresent = () => ModelFiles.Exists("cue-detr.onnx", baseDir, modelsDir),
            },
        };
        return list;
    }
}
