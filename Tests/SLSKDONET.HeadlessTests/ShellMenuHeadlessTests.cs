using System.Linq;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Configuration;
using SLSKDONET.Events;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Views.Avalonia;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>UI uplift U2 in the real main window: the menu went from 13 entries to 8, so every page must still
/// be one or two clicks away, and the menu, tabs and Back must agree about where you are.</summary>
[Collection("HeadlessMainWindow")]
public sealed class ShellMenuHeadlessTests
{
    [Fact]
    public void EveryPage_IsReachedFromTheMenuAndTabs_AndBothShowWhereYouAre()
    {
        WithLabs(s =>
        {
            foreach (var (entry, tab, page) in new[]
            {
                ("NavHome", null, PageType.Home), ("NavLibrary", null, PageType.Library), ("NavCueForge", null, PageType.CueForge),
                ("NavGetMusic", "NavSearch", PageType.Search), ("NavGetMusic", "NavImport", PageType.Import),
                ("NavGetMusic", "NavInbox", PageType.Projects), ("NavGetMusic", "NavIntake", PageType.Intake),
                ("NavFlowBuilder", null, PageType.FlowBuilder), ("NavUsers", null, PageType.Users),
                ("NavLabs", "NavSets", PageType.Sets), ("NavLabs", "NavEditLab", PageType.EditLab),
                ("NavAnalysis", "NavStatistics", PageType.Statistics), ("NavAnalysis", "NavAnalysisPage", PageType.Analysis),
                ("NavSettings", "NavVault", PageType.Vault), ("NavSettings", "NavSettingsPage", PageType.Settings),
            })
            {
                Click(s, entry);
                if (tab != null) Click(s, tab);
                Assert.Equal(page, s.MainVm.CurrentPageType);

                var selected = s.Window.GetVisualDescendants().OfType<Button>()
                    .Where(b => b.IsEffectivelyVisible && b.Classes.Contains("selected") && b.Name?.StartsWith("Nav") == true)
                    .Select(b => b.Name).ToArray();
                Assert.Equal(tab == null ? new[] { entry } : new[] { entry, tab }, selected);
            }
        });
    }

    [Fact]
    public void GetMusic_ReopensTheTabYouUsedLast_AndBackStillStepsThroughPages()
    {
        WithLabs(s =>
        {
            Click(s, "NavGetMusic");
            Click(s, "NavInbox");
            Click(s, "NavLibrary");
            Assert.False(s.MainVm.HasPageTabs);
            Click(s, "NavGetMusic");
            Assert.Equal(PageType.Projects, s.MainVm.CurrentPageType);

            s.MainVm.GoBackCommand.Execute(null);
            s.PumpUi(10);
            Assert.Equal(PageType.Library, s.MainVm.CurrentPageType);
            s.MainVm.NavigateSearchCommand.Execute(null); // the shortcut goes straight to its own page
            s.PumpUi(10);
            Assert.Equal(PageType.Search, s.MainVm.CurrentPageType);
        });
    }

    [Fact]
    public void RailLabels_FitTheRail_AndThePageGetsTheWidth()
    {
        WithLabs(s =>
        {
            Click(s, "NavLibrary");
            s.MainVm.NavSidebarWidth = 200;
            s.PumpUi(10);
            var page = (Control)s.MainVm.CurrentPage!;
            var wide = page.Bounds.Width;

            s.MainVm.IsNavigationMini = true;
            s.PumpUi(10);
            Assert.Equal(wide + 128, page.Bounds.Width, 1);
            foreach (var label in s.Window.GetVisualDescendants().OfType<Button>()
                         .Where(b => b.IsEffectivelyVisible && b.Classes.Contains("nav") && b.Name?.StartsWith("Nav") == true)
                         .SelectMany(b => b.GetVisualDescendants().OfType<TextBlock>()))
            {
                Assert.True(label.IsEffectivelyVisible, label.Text);
                Assert.True(label.TextLayout.Width <= 64, $"{label.Text}: {label.TextLayout.Width}");
            }
        });
    }

    [Fact]
    public void EmptyTopBar_MovesTheWindow_ButItsControlsStillWork()
    {
        WithLabs(s =>
        {
            var bar = s.Window.FindControl<Border>("ShellTopBar")!;
            Assert.False(MergedTitleBar.IsInteractive(bar, s.Window));
            var back = s.Window.FindControl<Button>("NavBackButton")!;
            Assert.True(MergedTitleBar.IsInteractive(back.GetVisualDescendants().OfType<PathIcon>().First(), s.Window));
            foreach (var tipped in bar.GetVisualDescendants().OfType<Control>().Where(c => ToolTip.GetTip(c) != null))
                Assert.True(MergedTitleBar.IsInteractive(tipped, s.Window));
        });
    }

    private static void WithLabs(System.Action<HeadlessSession> test) => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var config = s.Provider.GetRequiredService<AppConfig>();
        var events = s.Provider.GetRequiredService<IEventBus>();
        var (labs, visible, width) = (config.LabsEnabled, s.MainVm.IsCreativeVisible, s.MainVm.NavSidebarWidth);
        config.LabsEnabled = true;
        events.Publish(new LabsEnabledChangedEvent(true));
        s.PumpUi(5);
        try { test(s); }
        finally
        {
            config.LabsEnabled = labs;
            events.Publish(new LabsEnabledChangedEvent(visible));
            s.MainVm.NavSidebarWidth = width;
            s.PumpUi(5);
            s.Reset();
        }
    });

    private static void Click(HeadlessSession s, string name)
    {
        var button = s.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);
        Assert.True(button.IsEffectivelyVisible, name);
        button.Command!.Execute(button.CommandParameter);
        s.PumpUi(10);
    }
}
