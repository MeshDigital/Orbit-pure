using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using SLSKDONET.Configuration;
using SLSKDONET.Models;
using SLSKDONET.Services.Shell;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>#810: one of the two windows is on screen, both on the same player, and there is always a way back.</summary>
[Collection("HeadlessMainWindow")]
public sealed class MiniPlayerHeadlessTests
{
    [Fact]
    public void CtrlM_SwapsTheWindows_AndEveryWayOutBringsTheMainWindowBack() => WithPlayer((s, controller, player) =>
    {
        Action<MiniPlayerWindow>[] waysOut =
        {
            w => Key(s, w, PhysicalKey.Escape),
            w => Key(s, w, PhysicalKey.M, RawInputModifiers.Control),
            w => w.Close(),
            _ => s.Window.Show(), // the tray, a notification
        };
        s.Window.Width = 1111; // not the saved size: it must survive the trip
        foreach (var leave in waysOut)
        {
            var mini = Open(s, controller);
            Assert.False(s.Window.IsVisible);
            Assert.True(mini.Topmost);
            Assert.Same(player, mini.DataContext);
            leave(mini);
            s.PumpUi(10);
            Assert.True(s.Window.IsVisible);
            Assert.False(mini.IsVisible);
            Assert.Null(controller.Window);
            Assert.Equal(1111, s.Window.Width);
        }
    });

    [Fact]
    public void BothSizes_KeepTheirButtonsInside_AndNameThem() => WithPlayer((s, controller, player) =>
    {
        typeof(PlayerViewModel).GetProperty(nameof(PlayerViewModel.IsTrackOpen))!.SetValue(player, true);
        var mini = Open(s, controller);
        Check(mini, 100, 150);
        double compact = mini.Bounds.Height;

        typeof(PlayerViewModel).GetProperty(nameof(PlayerViewModel.IsDeckMixOpen))!.SetValue(player, true);
        Settle(s, mini);
        Assert.True(mini.Bounds.Height > compact + 56, $"{compact} -> {mini.Bounds.Height}"); // the timeline, minus the waveform it replaces
        typeof(PlayerViewModel).GetProperty(nameof(PlayerViewModel.IsDeckMixOpen))!.SetValue(player, false);

        mini.IsShade = true;
        Settle(s, mini);
        Check(mini, 30, 40);

        // The size is remembered.
        mini.Close();
        s.PumpUi(10);
        Assert.True(Open(s, controller).IsShade);
    });

    [Fact]
    public void Space_PlaysOrPauses_AndDoesNotRepeatTheButtonClickedLast() => WithPlayer((s, controller, player) =>
    {
        var mini = Open(s, controller);
        player.IsPlaying = true;
        var like = mini.GetVisualDescendants().OfType<Button>().First(b => ReferenceEquals(b.Command, player.ToggleLikeCommand));
        like.Focus(NavigationMethod.Pointer);
        bool liked = player.IsCurrentTrackLiked;
        Key(s, mini, PhysicalKey.Space);
        Assert.False(player.IsPlaying);
        Assert.Equal(liked, player.IsCurrentTrackLiked);
    });

    private static void Check(MiniPlayerWindow mini, double min, double max)
    {
        Assert.InRange(mini.Bounds.Height, min, max);
        Assert.Equal(380, mini.Bounds.Width);
        var buttons = mini.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
        Assert.NotEmpty(buttons);
        foreach (var b in buttons)
        {
            var name = AutomationProperties.GetName(b);
            Assert.False(string.IsNullOrEmpty(name));
            var area = new Rect(b.TranslatePoint(default, mini)!.Value, b.Bounds.Size);
            Assert.True(new Rect(mini.Bounds.Size).Contains(area), $"{name} {area} in {mini.Bounds.Size}");
            foreach (var other in buttons.Where(o => o != b))
                Assert.False(area.Intersects(new Rect(other.TranslatePoint(default, mini)!.Value, other.Bounds.Size)), $"{name} overlaps {AutomationProperties.GetName(other)}");
        }
    }

    private static MiniPlayerWindow Open(HeadlessSession s, MiniPlayerController controller)
    {
        s.PressKey(global::Avalonia.Input.Key.M, KeyModifiers.Control);
        Assert.NotNull(controller.Window);
        Settle(s, controller.Window!);
        return controller.Window!;
    }

    private static void Settle(HeadlessSession s, Window w)
    {
        for (int i = 0; i < 3; i++) { s.PumpUi(10); w.UpdateLayout(); }
    }

    private static void Key(HeadlessSession s, Window w, PhysicalKey key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        w.KeyPressQwerty(key, modifiers);
        s.PumpUi(5);
        if (w.IsVisible) w.KeyReleaseQwerty(key, modifiers);
        s.PumpUi(10);
    }

    private static void WithPlayer(Action<HeadlessSession, MiniPlayerController, PlayerViewModel> test) => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var player = s.MainVm.PlayerViewModel;
        var controller = s.Provider.GetRequiredService<MiniPlayerController>();
        controller.Start(s.Window, player); // once; later calls do nothing
        var config = s.Provider.GetRequiredService<AppConfig>();
        config.MiniPlayerShade = false;
        double width = s.Window.Width;
        try
        {
            player.ClearQueue();
            s.PumpUi(10);
            player.CurrentTrack = new PlaylistTrackViewModel(new PlaylistTrack { Id = Guid.NewGuid(), Artist = "Sub Focus", Title = "Solar System" });
            test(s, controller, player);
        }
        finally
        {
            typeof(PlayerViewModel).GetProperty(nameof(PlayerViewModel.IsDeckMixOpen))!.SetValue(player, false);
            controller.Window?.Close();
            s.PumpUi(10);
            if (!s.Window.IsVisible) s.Window.Show();
            config.MiniPlayerShade = false;
            s.Window.Width = width;
            s.Reset();
        }
    });
}
