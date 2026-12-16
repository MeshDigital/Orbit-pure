using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SLSKDONET.Services.Platform;
using SLSKDONET.Services.Setup;
using SLSKDONET.Tests.Services.Platform;
using SLSKDONET.ViewModels.Setup;
using Xunit;

namespace SLSKDONET.Tests.Setup;

/// <summary>
/// The wizard's audio step tells the user which heavy features their PC can't run, and installs
/// FFmpeg without being asked when it's missing.
/// </summary>
public class AudioStepHardwareTests
{
    private static AudioStepViewModel Create(FakeAudio audio, bool analyzeNewDownloads = true)
    {
        var settings = new Mock<ISetupSettingsGateway>();
        settings.Setup(s => s.ReadAudio()).Returns(new SetupAudioSettings("WasapiShared", null, analyzeNewDownloads));
        return new AudioStepViewModel(audio, settings.Object, NullLogger.Instance);
    }

    [Theory]
    [InlineData("ffmpeg version 9.0.2-essentials_build-www.gyan.dev Copyright (c)", "9.0.2", "Installed · v9.0.2")]
    [InlineData("ffmpeg version n7.1 Copyright (c)", "7.1", "Installed · v7.1")]
    [InlineData("ffmpeg version N-122209-gb934dd1d4b-20251220 Copyright (c)", "N-122209-gb934dd1d4b-20251220", "Installed")]
    [InlineData("something else", "unknown", "Installed")]
    public async Task FfmpegVersion_IsShownOnlyWhenThereIsOne(string output, string version, string text)
    {
        Assert.Equal(version, SLSKDONET.ViewModels.SettingsViewModel.ParseFfmpegVersion(output));

        var step = Create(new FakeAudio { FfmpegVersion = version });
        await step.InitializeAsync();

        Assert.Equal(text, step.FfmpegText);
    }

    [Fact]
    public async Task Summary_NamesTheDriverTheWayPeopleDo()
    {
        var step = Create(new FakeAudio());
        await step.InitializeAsync();
        step.Status = SetupStepStatus.Configured;

        Assert.Equal("WasapiShared", step.OutputMode); // what config.ini keeps
        Assert.StartsWith("WASAPI · System default", step.SummaryDetail);
    }

    [Fact]
    public async Task WeakLaptop_ListsStemSeparationAsSwitchedOff()
    {
        var step = Create(new FakeAudio { Hardware = HardwareCapabilitiesTests.Machine(ramGb: 8, cores: 4) });
        await step.InitializeAsync();

        Assert.True(step.HasBlockedFeatures);
        var blocked = Assert.Single(step.BlockedFeatures);
        Assert.Equal(HardwareFeature.StemSeparation, blocked.Feature);
        Assert.False(string.IsNullOrEmpty(blocked.Reason));
        Assert.True(step.AnalyzeNewDownloads);
    }

    [Fact]
    public async Task MachineBelowAnalysisMinimum_TurnsAutoAnalysisOff()
    {
        var step = Create(new FakeAudio { Hardware = HardwareCapabilitiesTests.Machine(ramGb: 2, cores: 2) });
        await step.InitializeAsync();

        Assert.False(step.IsAnalysisAllowed);
        Assert.False(step.AnalyzeNewDownloads);
        Assert.Contains(step.BlockedFeatures, f => f.Feature == HardwareFeature.TrackAnalysis);
    }

    [Fact]
    public async Task StrongPc_RunsEverything()
    {
        var step = Create(new FakeAudio());
        await step.InitializeAsync();

        Assert.True(step.RunsEverything);
        Assert.Empty(step.BlockedFeatures);
    }

    [Fact]
    public async Task MissingFfmpeg_IsInstalledAutomatically()
    {
        var audio = new FakeAudio { FfmpegAvailable = false, CanInstallFfmpeg = true };
        var step = Create(audio);

        await step.InitializeAsync();
        await step.InstallFfmpegAsync(); // no-op if the automatic install is already done

        Assert.Equal(1, audio.FfmpegInstalls);
        Assert.True(step.FfmpegIsOk);
        Assert.False(step.ShowInstallFfmpegButton);
    }

    [Fact]
    public async Task MissingFfmpegWhereItCantBeInstalled_ShowsTheManualHint()
    {
        var audio = new FakeAudio { FfmpegAvailable = false, CanInstallFfmpeg = false };
        var step = Create(audio);

        await step.InitializeAsync();

        Assert.Equal(0, audio.FfmpegInstalls);
        Assert.True(step.ShowManualFfmpegHelp);
        Assert.Contains("package manager", step.ManualFfmpegHint);
    }
}
