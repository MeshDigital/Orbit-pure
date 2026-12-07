using System;
using System.IO;
using SLSKDONET.Services.Components;
using SLSKDONET.Services.Setup;
using Xunit;

namespace SLSKDONET.Tests.Services.Components;

public sealed class OptionalModelsAdvisorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"orbit-opt-advisor-{Guid.NewGuid():N}");

    public OptionalModelsAdvisorTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void BuildAnalysisRecommendation_ListsMissingPacks_AndClearsWhenAllInstalled()
    {
        var baseDir = Path.Combine(_dir, "app");
        var dlDir = Path.Combine(_dir, "downloads");
        Directory.CreateDirectory(dlDir);

        var initial = OptionalModelsAdvisor.BuildAnalysisRecommendation(baseDir, dlDir);
        Assert.NotNull(initial);
        Assert.Contains("LAION CLAP", initial!);
        Assert.Contains("CUE-DETR", initial!);

        // Install CLAP + CUE-DETR + GPU stems into download directory
        File.WriteAllBytes(Path.Combine(dlDir, "clap_htsat_audio_fp32.onnx"), new byte[] { 1 });
        File.WriteAllText(Path.Combine(dlDir, "clap_text_prototypes.json"), "{}");
        File.WriteAllBytes(Path.Combine(dlDir, "cue-detr.onnx"), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(dlDir, "htdemucs_ext_stft.onnx"), new byte[] { 1 });

        Assert.Null(OptionalModelsAdvisor.BuildAnalysisRecommendation(baseDir, dlDir));
        Assert.Null(OptionalModelsAdvisor.BuildCueForgeRecommendation(baseDir, dlDir));
    }

    [Fact]
    public void BuildCueForgeRecommendation_MentionsCueDetr_WhenMissing()
    {
        var baseDir = Path.Combine(_dir, "app2");
        var dlDir = Path.Combine(_dir, "downloads2");
        Directory.CreateDirectory(dlDir);

        var msg = OptionalModelsAdvisor.BuildCueForgeRecommendation(baseDir, dlDir);
        Assert.NotNull(msg);
        Assert.Contains("CUE-DETR", msg!);
        Assert.Contains("recommended to enhance", msg!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UpgradeFromV23_TriggersUpgradeWizardForNewOptionalModels()
    {
        var signals = new FirstRunSignals(
            SetupCompleted: true,
            SetupVersion: 23,
            Username: "dj",
            HasStoredCredentials: true,
            DownloadDirectory: @"C:\Music",
            SharedFolderPath: "",
            TrackCount: 100,
            LibraryFolderCount: 1);

        var result = FirstRunDetector.Evaluate(signals, @"C:\Default");
        Assert.Equal(FirstRunDecision.UpgradeWizard, result.Decision);
    }
}
