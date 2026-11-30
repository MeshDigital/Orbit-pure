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
        Assert.True(FirstRunDetector.CurrentSetupVersion >= 23);
        Assert.Contains(new WhatsNewStepViewModel().Items, i => i.Title.Contains("Components"));
    }
}
