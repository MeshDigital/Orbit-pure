using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using SLSKDONET.ViewModels;
using SLSKDONET.Views;
using SLSKDONET.Views.Avalonia;
using SLSKDONET.Views.Avalonia.Controls;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>Every player view shows one waveform: the track, or during a mix both tracks over each other.</summary>
[Collection("HeadlessMainWindow")]
public sealed class OneWaveformHeadlessTests
{
    public static IEnumerable<object[]> Views() => new[]
    {
        new object[] { typeof(PlayerDeck) },
        new object[] { typeof(NowPlayingPage) }, new object[] { typeof(ExpandedPlayerView) },
    };

    [Theory]
    [MemberData(nameof(Views))]
    public void OneWaveform_BeforeAndDuringAMix_AndSeekingStays(Type view) => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var player = s.MainVm.PlayerViewModel;
        var control = view == typeof(NowPlayingPage) ? new NowPlayingPage(player) : (Control)Activator.CreateInstance(view)!;
        control.DataContext = player;
        var window = new Window { Width = 1300, Height = 900, Content = control };
        try
        {
            player.CurrentTrack = new PlaylistTrackViewModel(new SLSKDONET.Models.PlaylistTrack { Id = Guid.NewGuid(), Title = "One", Artist = "Test" });
            Set(player, nameof(PlayerViewModel.IsTrackOpen), true);
            Set(player, nameof(PlayerViewModel.IsDeckMixOpen), false);
            window.Show();
            s.PumpUi(15);
            Assert.Equal(1, Shown<WaveformControl>(control));
            Assert.Equal(0, Shown<SeekLine>(control));

            foreach (var stage in control.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("mix-stage"))) stage.Transitions = null;
            Set(player, nameof(PlayerViewModel.IsDeckMixOpen), true);
            s.PumpUi(15);
            Assert.Equal(0, Shown<WaveformControl>(control));
            Assert.Equal(1, Shown<TransitionOverlayControl>(control));

            // The line still seeks: a click halfway asks for 0.5.
            var line = control.GetVisualDescendants().OfType<SeekLine>().Single();
            Assert.True(line.IsEffectivelyVisible && line.Bounds.Height >= 16);
            float? asked = null;
            line.SeekCommand = new RelayCommand<float>(f => asked = f);
            var middle = line.TranslatePoint(new Point(line.Bounds.Width / 2, line.Bounds.Height / 2), window)!.Value;
            window.MouseDown(middle, MouseButton.Left);
            window.MouseUp(middle, MouseButton.Left);
            Assert.NotNull(asked);
            Assert.Equal(0.5, asked!.Value, 2);
        }
        finally
        {
            window.Close();
            Set(player, nameof(PlayerViewModel.IsDeckMixOpen), false);
            player.CurrentTrack = null;
            s.PumpUi(5);
            s.Reset();
        }
    });

    private static int Shown<T>(Control root) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Count(c => c.IsEffectivelyVisible && c.Bounds.Height > 0);

    private static void Set(PlayerViewModel player, string property, object value) =>
        typeof(PlayerViewModel).GetProperty(property)!.SetValue(player, value);
}
