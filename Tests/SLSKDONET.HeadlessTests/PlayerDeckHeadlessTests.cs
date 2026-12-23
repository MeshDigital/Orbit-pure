using System;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Events;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia;
using SLSKDONET.Views.Avalonia.Controls;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>UI uplift U3b in the real main window: the deck replaces both old transports at once, takes its
/// height from the page, and gives everything back when it is switched off.</summary>
[Collection("HeadlessMainWindow")]
public sealed class PlayerDeckHeadlessTests
{
    [Fact]
    public void SwitchingTheDeckOn_LeavesOneTransport_AndTheMixStageTakesItsHeightFromThePage()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            var player = s.MainVm.PlayerViewModel;
            var events = s.Provider.GetRequiredService<IEventBus>();
            try
            {
                events.Publish(new PlayerDeckChangedEvent(false, false));
                player.ClearQueue();
                s.PumpUi(10); // clears the current track a moment later
                s.Navigation.NavigateTo("Library");
                player.CurrentTrack = new PlaylistTrackViewModel(new PlaylistTrack { Id = Guid.NewGuid(), Artist = "Artist", Title = "Title" });
                player.IsPlayerVisible = true; // as pressing Play does
                s.PumpUi(15);
                Assert.True(s.MainVm.ShowBottomPlayerDrawer, $"page {s.MainVm.CurrentPageType}, zen {s.MainVm.IsZenMode}, visible {player.IsPlayerVisible}, track {player.HasCurrentTrack}");
                Assert.Equal(2, PlayButtons(s)); // top bar and bottom bar, as before
                Assert.Null(Find<PlayerDeck>(s));

                events.Publish(new PlayerDeckChangedEvent(true, false));
                s.PumpUi(15);
                var deck = Find<PlayerDeck>(s);
                Assert.NotNull(deck);
                Assert.Null(Find<HorizontalPlayerControl>(s));
                Assert.Equal(1, PlayButtons(s));

                var stage = deck!.GetVisualDescendants().OfType<Border>().First(b => b.Name == "MixStage");
                stage.Transitions = null;
                var page = (Control)s.MainVm.CurrentPage!;
                s.PumpUi(5);
                double before = page.Bounds.Height, deckBefore = deck.Bounds.Height;
                Assert.Equal(0, stage.Bounds.Height);

                typeof(PlayerViewModel).GetProperty(nameof(PlayerViewModel.IsDeckMixOpen), BindingFlags.Instance | BindingFlags.Public)!
                    .SetValue(player, true);
                s.PumpUi(10);
                Assert.True(stage.Bounds.Height > 100);
                Assert.Equal(deck.Bounds.Height - deckBefore, before - page.Bounds.Height, 1);
                Assert.True(deck.GetVisualDescendants().OfType<WaveformControl>().Single().Bounds.Height > 0); // seeking stays possible

                // Top bar hidden (F11): the deck has the transport, so no floating button on top of it.
                s.MainVm.IsTopCommandBarVisible = false;
                Assert.False(s.MainVm.ShowFloatingPlayButton);
                s.MainVm.IsZenMode = true;
                Assert.True(s.MainVm.ShowFloatingPlayButton);
                s.MainVm.IsZenMode = false;
                Assert.False(s.MainVm.ShowFloatingPlayButton);
                s.PumpUi(5);

                // No track: nothing to control, so the top bar's transport is the one on screen.
                player.CurrentTrack = null;
                s.PumpUi(10);
                Assert.Null(Find<PlayerDeck>(s));
                Assert.Equal(1, PlayButtons(s));
            }
            finally
            {
                typeof(PlayerViewModel).GetProperty(nameof(PlayerViewModel.IsDeckMixOpen))!.SetValue(player, false);
                events.Publish(new PlayerDeckChangedEvent(true, false));
                player.CurrentTrack = null;
                s.PumpUi(5);
                s.Reset();
            }
        });
    }

    private static T? Find<T>(HeadlessSession s) where T : Control =>
        s.Window.GetVisualDescendants().OfType<T>().FirstOrDefault(c => c.IsEffectivelyVisible);

    private static int PlayButtons(HeadlessSession s) => s.Window.GetVisualDescendants().OfType<Button>()
        .Count(b => b.IsEffectivelyVisible && ReferenceEquals(b.Command, s.MainVm.PlayerViewModel.TogglePlayPauseCommand));
}
