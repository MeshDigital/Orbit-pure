using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using SLSKDONET.Models;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia;
using SLSKDONET.Views.Avalonia.Controls;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>
/// #845 (SW32): in the full-screen player the visual fills the whole window and "Up next" lies
/// over it on the right. PR #837 had shrunk the visual to the left column, which left a dark strip
/// behind "Up next" once it faded out with the rest of the controls.
/// </summary>
[Collection("HeadlessMainWindow")]
public sealed class ExpandedPlayerUpNextHeadlessTests
{
    [Theory]
    [InlineData(1100)]
    [InlineData(1400)]
    [InlineData(1920)]
    public void Visual_FillsWholeWidth_WithUpNextOpen(int width)
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            var player = s.MainVm.PlayerViewModel;
            player.ClearQueue();
            s.PumpUi(5);

            var window = new Window { Width = width, Height = 900 };
            try
            {
                player.Queue.Add(new PlaylistTrackViewModel(new PlaylistTrack
                {
                    Id = Guid.NewGuid(),
                    Artist = "Artist",
                    Title = "Next up",
                    TrackUniqueHash = $"up-next-{Guid.NewGuid():N}",
                }));
                player.IsExpandedQueueVisible = true;

                var view = new ExpandedPlayerView { DataContext = player };
                window.Content = view;
                window.Show();
                s.PumpUi(15);

                var queueColumn = view.FindControl<Panel>("QueueColumn");
                Assert.NotNull(queueColumn);
                Assert.True(queueColumn!.IsEffectivelyVisible, "Up next must be showing for this check.");

                var visual = view.GetVisualDescendants().OfType<OrbitVisualizerCanvas>().Single();
                Assert.Equal(view.Bounds.Width, visual.Bounds.Width, precision: 0);

                // Up next sits over the visual, on the right edge.
                var queueLeft = queueColumn.TranslatePoint(new Point(0, 0), view)!.Value.X;
                Assert.Equal(view.Bounds.Width - queueColumn.Bounds.Width, queueLeft, precision: 0);
            }
            finally
            {
                window.Close();
                player.IsExpandedQueueVisible = false;
                player.ClearQueue();
                s.PumpUi(5);
            }
        });
    }
}
