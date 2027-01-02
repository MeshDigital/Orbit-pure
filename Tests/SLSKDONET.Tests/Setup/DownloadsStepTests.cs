using System;
using System.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Services.Components;
using SLSKDONET.Services.Setup;
using SLSKDONET.ViewModels.Components;
using SLSKDONET.ViewModels.Setup;
using Xunit;

namespace SLSKDONET.Tests.Setup;

/// <summary>
/// Setup v23: the Downloads step (the Components list) is offered on a fresh install and to upgraders,
/// because it's a new configurable step (CLAUDE.md release checklist).
/// </summary>
public sealed class DownloadsStepTests
{
    private static ComponentsViewModel Components()
    {
        var component = new ComponentDefinition
        {
            Id = "x", Name = "X", Purpose = "p", Unlocks = "u", Source = "s", Kind = ComponentKind.Bundled, IsPresent = () => true,
        };
        return new ComponentsViewModel(new ComponentManager(new[] { component }), postToUi: a => a());
    }

    private static SetupWizardViewModel Wizard(SetupSandbox sandbox, SetupWizardMode mode) => new(
        sandbox.State, sandbox.Soulseek, sandbox.SettingsGateway(), sandbox.LibraryFolders,
        new SetupFolderService(null, canWrite: _ => true, freeBytes: _ => 100L * 1024 * 1024 * 1024),
        sandbox.Picker, sandbox.Spotify, sandbox.Audio, NullLogger<SetupWizardViewModel>.Instance, sandbox.Notifications,
        mode: mode, components: Components());

    [Theory]
    [InlineData(SetupWizardMode.FirstRun)]
    [InlineData(SetupWizardMode.Upgrade)]
    public void TheDownloadsStep_IsOffered_RightBeforeDone(SetupWizardMode mode)
    {
        using var sandbox = new SetupSandbox();
        var wizard = Wizard(sandbox, mode);

        var downloads = Assert.Single(wizard.Steps.OfType<ComponentsStepViewModel>());
        Assert.Same(wizard.Done, wizard.Steps[^1]);
        Assert.Same(downloads, wizard.Steps[^2]);
        Assert.True(downloads.CanSkip);
        Assert.Equal("1 of 1 ready", downloads.SummaryDetail);
    }

    [Fact]
    public void ThisReleaseBumpsTheSetupVersion_SoUpgradersSeeIt()
    {
        // v0.7.1 = setup version 28. Upgraders still get the Components (Downloads) step itself,
        // so What's new describes this release only.
        Assert.True(FirstRunDetector.CurrentSetupVersion >= 28);
        Assert.Contains(new WhatsNewStepViewModel().Items, i => i.Title.Contains("Whole folders to Rekordbox"));
    }

    [Fact]
    public void RecommendedAndOptional_GroupCatalog_AndComputeDownloadRecommendedSize()
    {
        var rec1 = new ComponentDefinition
        {
            Id = "r1", Name = "R1", Purpose = "P1", Unlocks = "Core thing", Source = "S1",
            Kind = ComponentKind.Download, IsRecommended = true, CustomSizeBytes = 10_000_000,
            CustomInstall = (_, _) => System.Threading.Tasks.Task.FromResult((true, "ok")),
            IsPresent = () => false,
        };
        var rec2 = new ComponentDefinition
        {
            Id = "r2", Name = "R2", Purpose = "P2", Unlocks = "Already ready", Source = "S2",
            Kind = ComponentKind.Download, IsRecommended = true, CustomSizeBytes = 20_000_000,
            CustomInstall = (_, _) => System.Threading.Tasks.Task.FromResult((true, "ok")),
            IsPresent = () => true,
        };
        var opt = new ComponentDefinition
        {
            Id = "o1", Name = "O1", Purpose = "Po", Unlocks = "Extra stem model", Source = "So",
            Kind = ComponentKind.Download, IsRecommended = false,
            Downloads = new[] { new ComponentDownload("https://example.test/o1.onnx", "deadbeef", 5_000_000, "o1.onnx") },
            IsPresent = () => false,
        };

        using var manager = new ComponentManager(new[] { rec1, rec2, opt });
        using var vm = new ComponentsViewModel(manager, postToUi: a => a());

        Assert.Equal(new[] { "r1", "r2" }, vm.Recommended.Select(r => r.Id));
        Assert.Equal(new[] { "o1" }, vm.Optional.Select(r => r.Id));
        Assert.True(vm.HasRecommendedPending);
        Assert.Equal("Download recommended (10 MB)", vm.DownloadRecommendedLabel);
        Assert.Equal("Extra stem model.", vm.Optional[0].Summary);
        Assert.Contains("deadbeef", vm.Optional[0].ChecksumSummary);
        Assert.False(vm.Optional[0].IsDetailsExpanded);
        Assert.Equal("Details", vm.Optional[0].DetailsLabel);

        vm.Optional[0].ToggleDetailsCommand.Execute(null);
        Assert.True(vm.Optional[0].IsDetailsExpanded);
        Assert.Equal("Hide details", vm.Optional[0].DetailsLabel);

        vm.Optional[0].ToggleDetailsCommand.Execute(null);
        Assert.False(vm.Optional[0].IsDetailsExpanded);
        Assert.Equal("Details", vm.Optional[0].DetailsLabel);
    }

    [Fact]
    public async System.Threading.Tasks.Task DownloadRecommended_FailingOrCancellingOne_DoesNotStopOthers()
    {
        var cancelledStarted = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOther = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        var okInstalled = false;

        var failing = new ComponentDefinition
        {
            Id = "fail", Name = "Fail", Purpose = "p", Unlocks = "u", Source = "s",
            Kind = ComponentKind.Download, IsRecommended = true,
            CustomInstall = (_, _) => System.Threading.Tasks.Task.FromResult((false, "network error")),
            IsPresent = () => false,
        };
        var cancelled = new ComponentDefinition
        {
            Id = "cancel", Name = "Cancel", Purpose = "p", Unlocks = "u", Source = "s",
            Kind = ComponentKind.Download, IsRecommended = true,
            CustomInstall = async (_, ct) =>
            {
                cancelledStarted.TrySetResult();
                await releaseOther.Task.WaitAsync(ct);
                return (true, "ok");
            },
            IsPresent = () => false,
        };
        var succeeding = new ComponentDefinition
        {
            Id = "ok", Name = "Ok", Purpose = "p", Unlocks = "u", Source = "s",
            Kind = ComponentKind.Download, IsRecommended = true,
            CustomInstall = async (_, ct) =>
            {
                await releaseOther.Task.WaitAsync(ct);
                okInstalled = true;
                return (true, "ok");
            },
            IsPresent = () => okInstalled,
        };

        using var manager = new ComponentManager(new[] { failing, cancelled, succeeding });
        using var vm = new ComponentsViewModel(manager, postToUi: a => a());

        Assert.True(vm.DownloadRecommendedCommand.CanExecute(null));
        var task = vm.DownloadRecommendedAsync();
        await cancelledStarted.Task;
        vm.Rows[1].Cancel();
        releaseOther.TrySetResult();
        await task;

        Assert.False(vm.Rows[0].IsReady);
        Assert.Contains("network error", vm.Rows[0].Message);
        Assert.False(vm.Rows[1].IsReady);
        Assert.Contains("cancelled", vm.Rows[1].Message);
        Assert.True(vm.Rows[2].IsReady);
    }

    [Fact]
    public async System.Threading.Tasks.Task AudioStep_SummarySaysReady_WhenAllModelsArePresent()
    {
        using var sandbox = new SetupSandbox();
        var wizard = Wizard(sandbox, SetupWizardMode.FirstRun);
        var audio = Assert.Single(wizard.Steps.OfType<AudioStepViewModel>());

        await audio.InitializeAsync();

        Assert.Equal("Ready", audio.ModelsText);
    }
}
