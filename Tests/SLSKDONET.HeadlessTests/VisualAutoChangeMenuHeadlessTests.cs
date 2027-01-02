using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.VisualTree;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia;
using SLSKDONET.Views.Avalonia.Controls;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>#846: the "Change visual" menu in the full-screen player is wired to real choices.</summary>
[Collection("HeadlessMainWindow")]
public sealed class VisualAutoChangeMenuHeadlessTests
{
    [Fact]
    public void ClickingTheButton_OpensTheMenu_AndAChoiceSetsTheMode()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            var player = s.MainVm.PlayerViewModel;
            var previous = player.VisualAutoChangeMode;
            try
            {
                // The main window hosts the full-screen player; open it the way the app does.
                player.IsExpandedPlayerOpen = true;
                s.PumpUi(15);
                var view = s.Window.GetVisualDescendants().OfType<ExpandedPlayerView>().Single();

                var button = view.FindControl<Button>("VisualAutoChangeButton");
                Assert.NotNull(button);
                Assert.False(string.IsNullOrEmpty(ToolTip.GetTip(button!) as string), "Icon-only button needs a tooltip.");

                s.ClickControl(button!);
                s.PumpUi(10);
                var flyout = Assert.IsType<MenuFlyout>(button!.Flyout);
                Assert.True(flyout.IsOpen, "Clicking the button opens the menu.");

                var items = flyout.Items.OfType<MenuItem>().ToList();
                Assert.Equal(4, items.Count);
                var every16 = items.Single(i => (i.Header as string) == "Change it every 16 bars");
                Assert.True(every16.Command?.CanExecute(every16.CommandParameter), "Menu item must be bound to a command.");
                every16.Command!.Execute(every16.CommandParameter);
                flyout.Hide();
                s.PumpUi(10);

                Assert.Equal(VisualAutoChange.Every16Bars, player.VisualAutoChangeMode);

                // Reopened, the menu shows the choice.
                s.ClickControl(button);
                s.PumpUi(10);
                Assert.True(flyout.IsOpen);
                Assert.Equal(new[] { "Change it every 16 bars" },
                    flyout.Items.OfType<MenuItem>().Where(i => i.IsChecked).Select(i => i.Header as string));
                flyout.Hide();
                s.PumpUi(5);

                // With Auto on, Next used to change only the name: the picture and the name change together.
                var canvas = view.GetVisualDescendants().OfType<OrbitVisualizerCanvas>().Single();
                var name = view.FindControl<TextBlock>("VisualName")!;
                player.IsMetadataDrivenVisuals = true;
                s.PumpUi(5);
                var (shown, shownName) = (canvas.Preset, name.Text);
                player.CycleVisualizerPresetCommand.Execute().Subscribe();
                s.PumpUi(5);
                Assert.NotEqual(shown, canvas.Preset);
                Assert.NotEqual(shownName, name.Text);
                Assert.Equal(canvas.Preset.ToString(), name.Text!.Replace(" ", ""));
            }
            finally
            {
                player.IsExpandedPlayerOpen = false;
                player.VisualAutoChangeMode = previous;
                player.IsMetadataDrivenVisuals = false;
                s.PumpUi(5);
            }
        });
    }
}
