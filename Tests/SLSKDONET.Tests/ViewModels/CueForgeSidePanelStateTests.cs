using System.Collections.Generic;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Moq;
using SLSKDONET.Configuration;
using SLSKDONET.Data.Entities;
using SLSKDONET.Services;
using SLSKDONET.ViewModels;
using Xunit;

namespace SLSKDONET.Tests.ViewModels;

public class CueForgeSidePanelStateTests
{
    private static readonly object CueA = new(), CueB = new();

    [Fact]
    public void SelectingACue_OpensTheCueTab_AndEscGoesBack()
    {
        var panel = new CueForgeSidePanelState();
        panel.Choose(CueForgeSideTab.Generate);

        Assert.True(panel.OnSelectionChanged(CueA));
        Assert.Equal(CueForgeSideTab.Cue, panel.Tab);

        Assert.True(panel.OnSelectionChanged(null));
        Assert.Equal(CueForgeSideTab.Generate, panel.Tab);
    }

    [Fact]
    public void SelectingAnotherCue_StaysOnCue_AndEscStillGoesBack()
    {
        var panel = new CueForgeSidePanelState();
        panel.Choose(CueForgeSideTab.Grid);
        panel.OnSelectionChanged(CueA);

        Assert.False(panel.OnSelectionChanged(CueB));
        Assert.Equal(CueForgeSideTab.Cue, panel.Tab);
        panel.OnSelectionChanged(null);
        Assert.Equal(CueForgeSideTab.Grid, panel.Tab);
    }

    [Fact]
    public void PickingATabYourself_IsNotUndoneByEsc()
    {
        var panel = new CueForgeSidePanelState();
        panel.Choose(CueForgeSideTab.Generate);
        panel.OnSelectionChanged(CueA);
        panel.Choose(CueForgeSideTab.Grid);

        Assert.False(panel.OnSelectionChanged(null));
        Assert.Equal(CueForgeSideTab.Grid, panel.Tab);
    }

    [Fact]
    public void TheSameCueStayingSelected_DoesNotPullYouOffGenerate()
    {
        // A drop-rule change replaces the countdown cues but keeps (or clears) the selected one:
        // working in Generate with a cue selected must not bounce you back to Cue.
        var panel = new CueForgeSidePanelState();
        panel.OnSelectionChanged(CueA);
        panel.Choose(CueForgeSideTab.Generate);

        Assert.False(panel.OnSelectionChanged(CueA));
        Assert.Equal(CueForgeSideTab.Generate, panel.Tab);
        Assert.False(panel.OnSelectionChanged(null));
        Assert.Equal(CueForgeSideTab.Generate, panel.Tab);
    }
}

public class CueForgeSidePanelWiringTests
{
    [Fact]
    public async Task SelectingACueInTheViewModel_OpensTheCueTab_AndEscReturnsToGenerate()
    {
        var cues = new Mock<ICuePointService>();
        cues.Setup(s => s.GetByTrackIdAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<CuePointEntity> { new() { TrackUniqueHash = "h1", TimestampInSeconds = 32, Label = "Drop", SlotIndex = 0 } });
        var transport = new Mock<ICueForgeTransport> { DefaultValue = DefaultValue.Mock };
        transport.SetupGet(t => t.CurrentTrackChanged).Returns(Observable.Never<CueForgeTrackRef>());
        transport.SetupGet(t => t.PositionChanged).Returns(Observable.Never<(double, double)>());
        transport.SetupGet(t => t.IsPlayingChanged).Returns(Observable.Never<bool>());
        transport.SetupGet(t => t.IncomingMixChanged).Returns(Observable.Never<CueForgeIncomingMixInfo>());
        using var vm = new CueForgeViewModel(cues.Object, transport.Object, new AppConfig(), ui: a => { a(); return Task.CompletedTask; });
        await vm.LoadTrackAsync("h1", "Test", "Artist");

        vm.IsGenerateTab = true;
        Assert.False(vm.IsCueTab);

        vm.Session.SelectedCue = vm.Session.Cues[0];
        Assert.True(vm.IsCueTab);
        Assert.False(vm.IsGenerateTab);

        vm.Session.SelectedCue = null; // Esc
        Assert.True(vm.IsGenerateTab);
    }
}
