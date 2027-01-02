using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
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

/// <summary>The title bar's one status dot and one search, and the queue that pops up from the player deck.</summary>
[Collection("HeadlessMainWindow")]
public sealed class TitleBarAndQueueHeadlessTests
{
    [Fact]
    public void OneDot_ShowsTheState_InWordsToo_AndItsFlyoutListsAllThree() => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var connection = s.MainVm.ConnectionViewModel;
        var (wasConnected, wasLevel) = (connection.IsConnected, s.MainVm.StatusBar.ReputationLevel);
        var button = s.Window.FindControl<Button>("ConnectionsButton")!;
        try
        {
            Assert.Single(s.Window.FindControl<Border>("ShellTopBar")!.GetVisualDescendants().OfType<Control>(),
                c => c.Classes.Contains("status-dot") && c.IsEffectivelyVisible && c.FindAncestorOfType<BackgroundActivityChip>() == null);

            connection.IsConnected = false;
            Assert.Equal("Soulseek offline", s.MainVm.Connections.State);
            connection.IsConnected = true;
            s.MainVm.StatusBar.ReputationLevel = ReputationLevel.Healthy;
            Assert.True(s.MainVm.Connections.IsGood);
            s.MainVm.StatusBar.ReputationLevel = ReputationLevel.Critical;
            Assert.True(s.MainVm.Connections.IsWarning);
            Assert.Equal("Nothing shared", s.MainVm.Connections.State);
            Assert.Contains("Spotify", (string)ToolTip.GetTip(button)!);

            button.Flyout!.ShowAt(button);
            s.PumpUi(10);
            var panel = (Control)((Flyout)button.Flyout).Content!;
            Assert.Equal(3, panel.GetVisualDescendants().OfType<Button>().Count(b => b.IsEffectivelyVisible && b.Command != null));
        }
        finally
        {
            button.Flyout?.Hide();
            (connection.IsConnected, s.MainVm.StatusBar.ReputationLevel) = (wasConnected, wasLevel);
            s.Reset();
        }
    });

    [Fact]
    public void CtrlK_OpensTheSearch_TypingAndEnterOpenAPage_AndEscCloses() => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        s.Navigation.NavigateTo("Library");
        s.PumpUi(10);
        var view = s.Window.FindControl<CommandSearchView>("CommandSearchHost")!;
        Assert.False(view.IsEffectivelyVisible);

        s.PressKey(Key.K, KeyModifiers.Control);
        s.PumpUi(10);
        Assert.True(view.IsEffectivelyVisible);
        var box = view.FindControl<TextBox>("SearchInput")!;
        Assert.True(box.IsFocused);

        box.Text = "users";
        s.PumpUi(5);
        var results = view.FindControl<ListBox>("Results")!;
        Assert.True(results.SelectedIndex == s.MainVm.CommandSearch.SelectedIndex, $"list {results.SelectedIndex}, search {s.MainVm.CommandSearch.SelectedIndex}, lines {results.ItemCount}");
        // Enter must never open something that isn't marked.
        var marked = view.FindControl<ListBox>("Results")!.GetVisualDescendants().OfType<ListBoxItem>().Where(i => i.IsSelected).ToArray();
        Assert.Equal("Users", (Assert.Single(marked).DataContext as SLSKDONET.ViewModels.Shell.CommandSearchItem)?.Title);
        s.PressKey(Key.Down);
        Assert.Equal(1, results.SelectedIndex);
        s.PressKey(Key.Up);
        s.PressKey(Key.Enter);
        s.PumpUi(15);
        Assert.False(view.IsEffectivelyVisible);
        Assert.Equal(PageType.Users, s.MainVm.CurrentPageType);

        s.MainVm.OpenCommandSearchCommand.Execute(null);
        s.PumpUi(10);
        Assert.Equal(string.Empty, box.Text ?? string.Empty);
        s.PressKey(Key.Escape);
        s.PumpUi(5);
        Assert.False(view.IsEffectivelyVisible);
        Assert.Equal(PageType.Users, s.MainVm.CurrentPageType);
        s.Reset();
    });

    [Fact]
    public void SearchingTheLibrary_ShowsAllTracksNarrowedToTheText_WithoutOldFilters() => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var tracks = s.MainVm.LibraryViewModel.Tracks;
        try
        {
            tracks.IsFilterLiked = true;
            s.MainVm.OpenCommandSearchCommand.Execute(null);
            s.MainVm.CommandSearch.Query = "some artist";
            s.MainVm.CommandSearch.RunSelected();
            s.PumpUi(15);
            Assert.Equal(PageType.Library, s.MainVm.CurrentPageType);
            Assert.Equal("some artist", tracks.SearchText);
            Assert.False(tracks.IsFilterLiked);
        }
        finally
        {
            tracks.ClearFilters();
            s.Reset();
        }
    });

    [Theory]
    [InlineData(1440)]
    [InlineData(900)]
    [InlineData(560)]
    public void TheSearchBox_HasRoom_AndOverlapsNothing(double width) => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var old = s.Window.Width;
        s.Window.Width = width;
        try
        {
            for (int i = 0; i < 3; i++) { s.PumpUi(10); s.Window.UpdateLayout(); }
            var launcher = s.Window.FindControl<Button>("SearchLauncher")!;
            Assert.True(launcher.Bounds.Width >= 34, $"{launcher.Bounds}");
            Assert.Equal(1, launcher.Opacity);
            var grid = (Grid)launcher.Parent!;
            var parts = grid.Children.Where(c => c.IsEffectivelyVisible).Select(c => c.Bounds).OrderBy(b => b.X).ToArray();
            for (int i = 1; i < parts.Length; i++) Assert.True(parts[i].X >= parts[i - 1].Right - 0.5, string.Join(" | ", parts));
            Assert.True(parts[^1].Right <= grid.Bounds.Width + 0.5, $"{parts[^1]} in {grid.Bounds.Width}");
        }
        finally
        {
            s.Window.Width = old;
            s.PumpUi(10);
            s.Reset();
        }
    });

    [Fact]
    public void TheQueuePopsUpFromTheDeck_WithWorkingRows() => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var player = s.MainVm.PlayerViewModel;
        Button? button = null;
        try
        {
            player.ClearQueue();
            s.PumpUi(10);
            s.Navigation.NavigateTo("Library");
            var tracks = Enumerable.Range(1, 3).Select(i => new PlaylistTrackViewModel(new PlaylistTrack { Id = Guid.NewGuid(), Artist = "Artist", Title = $"Title {i}" })).ToArray();
            foreach (var t in tracks) player.Queue.Add(t);
            player.CurrentTrack = tracks[0];
            player.IsPlayerVisible = true;
            s.PumpUi(15);

            var deck = s.Window.GetVisualDescendants().OfType<PlayerDeck>().Single(d => d.IsEffectivelyVisible);
            button = deck.FindControl<Button>("QueueButton")!;
            button.Flyout!.ShowAt(button);
            s.PumpUi(15);
            Assert.False(player.IsQueueOpen); // the pop-up leaves the side panel alone

            var list = ((Control)((Flyout)button.Flyout).Content!).GetVisualDescendants().OfType<PlayerQueueList>().Single();
            var remove = list.GetVisualDescendants().OfType<Button>().Where(b => (string?)ToolTip.GetTip(b) == "Remove from queue").ToArray();
            Assert.Equal(3, remove.Length);
            Assert.Equal(3, list.GetVisualDescendants().OfType<Button>().Count(b => (string?)ToolTip.GetTip(b) == "Play this queued track now" && b.Command != null));

            remove[1].Command!.Execute(remove[1].CommandParameter);
            s.PumpUi(10);
            Assert.Equal(new[] { "Title 1", "Title 3" }, player.Queue.Select(t => t.TrackTitle));
        }
        finally
        {
            button?.Flyout?.Hide();
            player.ClearQueue();
            player.CurrentTrack = null; // the deck itself is on by default, and stays on
            s.PumpUi(10);
            s.Reset();
        }
    });
}
