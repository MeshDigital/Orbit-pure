using System;
using System.IO;
using System.Linq;
using SLSKDONET.Services.Components;
using SLSKDONET.Services.Platform;
using SLSKDONET.ViewModels.Components;
using Xunit;

namespace SLSKDONET.Tests.Services.Components;

/// <summary>Every dependency can be downloaded on every platform ORBIT runs on, and the app finds what was downloaded.</summary>
public sealed class ComponentPlatformTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetDirectoryName(SLSKDONET.Data.OrbitPaths.LibraryDbPath)!, "components-platform-" + Guid.NewGuid().ToString("N"));

    public ComponentPlatformTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* intentional: best-effort cleanup of the isolated test folder */ }
    }

    private System.Collections.Generic.IReadOnlyList<ComponentDefinition> Catalog(string rid) =>
        ComponentCatalog.Build(new DefaultToolLocator(baseDirectory: _dir, rid: rid, isWindows: rid.StartsWith("win"), isMacOS: rid.StartsWith("osx"), pathEnv: "", fileExists: _ => false),
            ffmpeg: null, baseDirectory: _dir, modelsDirectory: Path.Combine(_dir, "models"));

    [Theory]
    [InlineData("osx-arm64")]
    [InlineData("osx-x64")]
    [InlineData("linux-x64")]
    [InlineData("linux-arm64")]
    public void FFmpeg_IsADownload_OnMacOSAndLinux(string rid)
    {
        var ffmpeg = Catalog(rid).Single(c => c.Id == "ffmpeg");

        var file = Assert.Single(ffmpeg.Downloads);
        Assert.Equal("ffmpeg", file.TargetFileName);
        Assert.True(file.Executable);
        Assert.Equal(FfmpegInstallerService.InstallDirectory, ffmpeg.InstallDirectory);
    }

    [Fact]
    public void EssentiaAndNonCommercialModels_AreRemovedFromCatalog()
    {
        var catalog = Catalog("win-x64");

        Assert.DoesNotContain(catalog, c => c.Id == "essentia");
        Assert.DoesNotContain(catalog, c => c.Id == "genre-models");
        Assert.Single(catalog.Single(c => c.Id == "cue-detr").Downloads);
        Assert.StartsWith(ComponentCatalog.OrbitAssetsBase, catalog.Single(c => c.Id == "cue-detr").Downloads[0].Url);
    }

    [Fact]
    public void AMissingBundledComponent_ShowsMissing_WithADownloadButton()
    {
        var bundled = new ComponentDefinition
        {
            Id = "test-bundled",
            Name = "Test model",
            Purpose = "Test",
            Unlocks = "Test",
            Source = "Test",
            Kind = ComponentKind.Bundled,
            InstallDirectory = _dir,
            Downloads = new[] { ComponentCatalog.CueDetrFile },
            IsPresent = () => false,
        };
        var manager = new ComponentManager(new[] { bundled });

        Assert.Equal(ComponentState.Missing, manager.StateOf(bundled));
        var row = new ComponentRowViewModel(bundled, manager, null, a => a());
        Assert.True(row.ShowInstall);
        Assert.Equal("Missing", row.StatusText);
    }

    [Fact]
    public void CueDetr_IsAnOptionalDownload_NotBundled()
    {
        var cueDetr = Catalog("win-x64").Single(c => c.Id == "cue-detr");
        Assert.Equal(ComponentKind.Download, cueDetr.Kind);
        Assert.False(cueDetr.RestartToUse);
        Assert.Single(cueDetr.Downloads);

        var manager = new ComponentManager(new[] { cueDetr });
        Assert.Equal(ComponentState.NotInstalled, manager.StateOf(cueDetr));
    }

    [Fact]
    public void OptionalModelComponents_ReportNotInstalled_WhenIsolatedModelsDirectoryIsEmpty()
    {
        var catalog = Catalog("win-x64");
        var manager = new ComponentManager(catalog);

        foreach (var id in new[] { "stems-gpu", "stems-standard", "stems-hq", "clap-genre", "cue-detr" })
        {
            var component = catalog.Single(c => c.Id == id);
            Assert.Equal(ComponentState.NotInstalled, manager.StateOf(component));
        }
    }

    [Fact]
    public void CueDetr_BecomesInstalled_WhenModelExistsInIsolatedModelsDirectory()
    {
        var modelsDir = Directory.CreateDirectory(Path.Combine(_dir, "models")).FullName;
        var cueDetr = Catalog("win-x64").Single(c => c.Id == "cue-detr");
        var manager = new ComponentManager(new[] { cueDetr });

        Assert.Equal(ComponentState.NotInstalled, manager.StateOf(cueDetr));

        File.WriteAllBytes(Path.Combine(modelsDir, "cue-detr.onnx"), new byte[] { 1, 2, 3 });
        Assert.Equal(ComponentState.Installed, manager.StateOf(cueDetr));
    }

    [Fact]
    public void ModelFiles_UseTheBundledCopy_ThenTheDownloadedOne()
    {
        const string name = "test-model.onnx";
        var bundled = Directory.CreateDirectory(ModelFiles.BundledDirectory(_dir)).FullName;
        var downloads = Directory.CreateDirectory(Path.Combine(_dir, "downloads")).FullName;
        Assert.False(ModelFiles.Exists(name, _dir, downloads));

        File.WriteAllBytes(Path.Combine(downloads, name), new byte[] { 1 });
        Assert.Equal(Path.Combine(downloads, name), ModelFiles.Find(name, _dir, downloads));

        File.WriteAllBytes(Path.Combine(bundled, name), new byte[] { 2 });
        Assert.Equal(Path.Combine(bundled, name), ModelFiles.Find(name, _dir, downloads));
    }

    [Fact]
    public void DownloadedFFmpeg_IsFoundByTheToolLocator()
    {
        var linux = new DefaultToolLocator(baseDirectory: _dir, rid: "linux-x64", isWindows: false, isMacOS: false, pathEnv: "",
            managedFfmpegPath: Path.Combine(_dir, "ffmpeg", "ffmpeg"), fileExists: p => p == Path.Combine(_dir, "ffmpeg", "ffmpeg"));
        Assert.Equal(Path.Combine(_dir, "ffmpeg", "ffmpeg"), linux.Locate(ExternalTool.Ffmpeg));
    }
}
