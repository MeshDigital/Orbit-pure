using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Configuration;
using SLSKDONET.Views.Avalonia.Controls;
using Xunit;

namespace SLSKDONET.HeadlessTests;

[Collection("HeadlessMainWindow")]
public sealed class AccessibilityNameHeadlessTests
{
    private static readonly string[] LivePages =
    {
        "Home",
        "Search",
        "Library",
        "Projects",
        "NowPlaying",
        "CueForge",
        "FlowBuilder",
        "Sets",
        "Analysis",
        "EditLab",
        "Intake",
        "Vault",
        "Statistics",
        "Import",
        "ImportPreview",
        "Users",
        "Settings",
    };

    [Fact]
    public void IconButtonAutomationStyle_CoversButtonToggleRepeat_RespectsExplicitName_AndTracksDynamicTooltip()
    {
        HeadlessUiHost.Run(s =>
        {
            var iconBtn = new Button { Content = new PathIcon { Data = StreamGeometry.Parse("M0,0 L1,1") } };
            ToolTip.SetTip(iconBtn, "Queue");

            var toggleBtn = new ToggleButton { Content = new PathIcon { Data = StreamGeometry.Parse("M0,0 L1,1") } };
            ToolTip.SetTip(toggleBtn, "Repeat");

            var repeatBtn = new RepeatButton { Content = new PathIcon { Data = StreamGeometry.Parse("M0,0 L1,1") } };
            ToolTip.SetTip(repeatBtn, "Nudge left");

            var explicitBtn = new Button { Content = new PathIcon { Data = StreamGeometry.Parse("M0,0 L1,1") } };
            ToolTip.SetTip(explicitBtn, "Queue");
            AutomationProperties.SetName(explicitBtn, "Open queue panel");

            var dynamicBtn = new Button { Content = new PathIcon { Data = StreamGeometry.Parse("M0,0 L1,1") } };
            ToolTip.SetTip(dynamicBtn, "Play");

            var slider = new Slider { Minimum = 0, Maximum = 100 };
            ToolTip.SetTip(slider, "Volume");

            var waveform = new WaveformControl();
            var cueWaveform = new CueForgeWaveformControl();

            var panel = new StackPanel
            {
                Children = { iconBtn, toggleBtn, repeatBtn, explicitBtn, dynamicBtn, slider, waveform, cueWaveform }
            };

            var hostWindow = new Window { Width = 400, Height = 300, Content = panel };
            hostWindow.Show();
            try
            {
                s.PumpUi(10);

                Assert.Equal("Queue", ControlAutomationPeer.CreatePeerForElement(iconBtn).GetName());
                Assert.Equal("Repeat", ControlAutomationPeer.CreatePeerForElement(toggleBtn).GetName());
                Assert.Equal("Nudge left", ControlAutomationPeer.CreatePeerForElement(repeatBtn).GetName());
                Assert.Equal("Open queue panel", ControlAutomationPeer.CreatePeerForElement(explicitBtn).GetName());
                Assert.Equal("Play", ControlAutomationPeer.CreatePeerForElement(dynamicBtn).GetName());

                ToolTip.SetTip(dynamicBtn, "Pause");
                s.PumpUi(5);
                Assert.Equal("Pause", ControlAutomationPeer.CreatePeerForElement(dynamicBtn).GetName());

                Assert.Equal("Volume", ControlAutomationPeer.CreatePeerForElement(slider).GetName());

                var waveformName = ControlAutomationPeer.CreatePeerForElement(waveform).GetName();
                var cueWaveformName = ControlAutomationPeer.CreatePeerForElement(cueWaveform).GetName();
                Assert.False(string.IsNullOrWhiteSpace(waveformName));
                Assert.False(waveformName!.StartsWith("SLSKDONET.", StringComparison.Ordinal));
                Assert.False(waveformName.StartsWith("Avalonia.", StringComparison.Ordinal));
                Assert.False(string.IsNullOrWhiteSpace(cueWaveformName));
                Assert.False(cueWaveformName!.StartsWith("SLSKDONET.", StringComparison.Ordinal));
                Assert.False(cueWaveformName.StartsWith("Avalonia.", StringComparison.Ordinal));
            }
            finally
            {
                hostWindow.Close();
                s.PumpUi(5);
            }
        });
    }

    [Fact]
    public void AllMainPages_VisibleButtonsSlidersAndWaveforms_HaveAccessibleNames()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            var config = s.Provider.GetRequiredService<AppConfig>();
            var prevLabs = config.LabsEnabled;
            config.LabsEnabled = true;

            try
            {
                var offenders = new List<string>();

                foreach (var page in LivePages)
                {
                    s.Navigation.NavigateTo(page);
                    s.PumpUi(15);

                    foreach (var ctrl in s.Window.GetVisualDescendants().OfType<Control>())
                    {
                        if (!ctrl.IsEffectivelyVisible)
                            continue;
                        if (ctrl.TemplatedParent != null)
                            continue;
                        if (ctrl is ToggleSwitch or CheckBox)
                            continue;
                        if (ctrl is not (Button or ToggleButton or RepeatButton or Slider or WaveformControl or CueForgeWaveformControl))
                            continue;

                        var peer = ControlAutomationPeer.CreatePeerForElement(ctrl);
                        var name = peer.GetName();
                        if (string.IsNullOrWhiteSpace(name) ||
                            name.StartsWith("Avalonia.", StringComparison.Ordinal) ||
                            name.StartsWith("SLSKDONET.", StringComparison.Ordinal))
                        {
                            var tip = ToolTip.GetTip(ctrl);
                            offenders.Add($"{page}: <{ctrl.GetType().Name} Name='{ctrl.Name}' Tip='{tip}'> -> '{name}'");
                        }
                    }
                }

                Assert.True(offenders.Count == 0,
                    $"Controls missing screen-reader AutomationProperties.Name ({offenders.Count}):\n  " +
                    string.Join("\n  ", offenders));
            }
            finally
            {
                config.LabsEnabled = prevLabs;
                s.Reset();
            }
        });
    }
}
