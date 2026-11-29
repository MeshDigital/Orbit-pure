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
    public static IReadOnlyList<ComponentDefinition> Build(IToolLocator tools, FfmpegInstallerService? ffmpeg, string? baseDirectory = null)
    {
        var baseDir = baseDirectory ?? AppContext.BaseDirectory;
        var bundledModels = Path.Combine(baseDir, "Tools", "Essentia", "models");
        bool ModelFile(string dir, string name) => File.Exists(Path.Combine(dir, name));
        bool DemucsSet(Func<string, bool> has) =>
            new[] { bundledModels, ModelsDirectory, DemucsModelManager.GetUserModelDirectory() }.Any(dir => has(dir));

        var list = new List<ComponentDefinition>
        {
            new()
            {
                Id = "ffmpeg",
                Name = "FFmpeg",
                Purpose = "Decodes and inspects audio files.",
                Unlocks = "Fake-lossless detection, spectral quality checks, duplicate hashing, playing unusual formats",
                Source = $"FFmpeg {FfmpegInstallerService.Version}, gyan.dev Windows build (GPL)",
                Kind = ComponentKind.Download,
                CustomInstall = ffmpeg != null && FfmpegInstallerService.CanAutoInstall
                    ? async (progress, ct) => { var r = await ffmpeg.InstallAsync(progress, ct).ConfigureAwait(false); return (r.Success, r.Message); }
                    : null,
                CustomSizeBytes = 114_768_076,
                IsPresent = () => tools.IsAvailable(ExternalTool.Ffmpeg),
                ManualHint = FfmpegInstallerService.ManualInstallHint,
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
                InstallDirectory = ModelsDirectory,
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
                InstallDirectory = ModelsDirectory,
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
                Id = "essentia",
                Name = "Essentia analysis tool",
                Purpose = "Measures tempo, key, loudness and structure.",
                Unlocks = "Track analysis",
                Source = "Essentia streaming extractor (Universitat Pompeu Fabra); included with ORBIT for Windows",
                Kind = ComponentKind.Bundled,
                IsPresent = () => tools.IsAvailable(ExternalTool.Essentia),
                ManualHint = OperatingSystem.IsWindows()
                    ? "Missing from ORBIT's folder: reinstall ORBIT to restore it."
                    : "Not included for this platform yet; ORBIT's built-in analysis is used instead.",
            },
            new()
            {
                Id = "genre-models",
                Name = "Genre and mood models",
                Purpose = "Listen to a track and estimate its genre and mood.",
                Unlocks = "Genre and mood bars, similar tracks, the Genre view",
                Source = "Essentia Discogs-EffNet and MTG-Jamendo models (Universitat Pompeu Fabra); included with ORBIT",
                Kind = ComponentKind.Bundled,
                IsPresent = () => ModelFile(bundledModels, "discogs-effnet-bsdynamic-1.onnx") && ModelFile(bundledModels, "mtg_jamendo_genre-discogs-effnet-1.onnx"),
                ManualHint = "Missing from ORBIT's folder: reinstall ORBIT to restore them.",
            },
            new()
            {
                Id = "cue-detr",
                Name = "AI cue points (CUE-DETR)",
                Purpose = "Suggests cue points the way DJs place them.",
                Unlocks = "AI cue suggestions in Cue Forge",
                Source = "CUE-DETR (ETH Zürich DISCO, MIT), converted to ONNX; included with ORBIT",
                Kind = ComponentKind.Bundled,
                IsPresent = () => ModelFile(bundledModels, "cue-detr.onnx"),
                ManualHint = "Missing from ORBIT's folder: reinstall ORBIT to restore it.",
            },
        };
        return list;
    }
}
