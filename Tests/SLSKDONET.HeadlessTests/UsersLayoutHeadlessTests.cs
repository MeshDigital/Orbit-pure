using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>An open profile sits beside the chat; only without room for both does it slide over it.</summary>
[Collection("HeadlessMainWindow")]
public sealed class UsersLayoutHeadlessTests
{
    [Theory]
    [InlineData(1440, SplitViewDisplayMode.Inline)]
    [InlineData(900, SplitViewDisplayMode.Overlay)]
    public void Profile_DoesNotCoverTheMessageBox_WhenThereIsRoom(double width, SplitViewDisplayMode mode) => HeadlessUiHost.Run(s =>
    {
        s.Reset();
        var (w, h) = (s.Window.Width, s.Window.Height);
        (s.Window.Width, s.Window.Height) = (width, 900);
        UsersViewModel? users = null;
        try
        {
            s.Navigation.NavigateTo("Users");
            s.PumpUi(10);
            var page = s.Window.GetVisualDescendants().OfType<UsersPage>().Single(p => p.IsEffectivelyVisible);
            users = (UsersViewModel)page.DataContext!;
            users.OpenProfileCommand.Execute("layout_test").Subscribe(_ => { });
            for (int i = 0; i < 50 && users.SelectedProfile == null; i++) s.PumpUi(2);
            users.SelectedProfile!.IsInfoPanelOpen = true;
            for (int i = 0; i < 3; i++) { s.PumpUi(10); s.Window.UpdateLayout(); }

            var split = page.FindControl<SplitView>("ProfileSplit")!;
            Assert.Equal(mode, split.DisplayMode);
            Assert.True(split.IsPaneOpen);
            if (mode != SplitViewDisplayMode.Inline) return;
            var send = split.GetVisualDescendants().OfType<Button>().Single(b => b.Command == users.SelectedProfile.SendMessageCommand);
            double Right() => send.TranslatePoint(new Point(send.Bounds.Width, 0), split)!.Value.X;
            // The profile slides in, so give it the time of that animation.
            // Without a screen nothing moves by itself: the clock ticks here.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 5000 && Right() > split.Bounds.Width - split.OpenPaneLength)
            {
                Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                s.PumpUi(1);
                s.Window.UpdateLayout();
            }
            var right = Right();
            Assert.True(right <= split.Bounds.Width - split.OpenPaneLength, $"Send ends at {right}, profile starts at {split.Bounds.Width - split.OpenPaneLength}");
        }
        finally
        {
            users?.CloseProfileCommand.Execute().Subscribe(_ => { });
            (s.Window.Width, s.Window.Height) = (w, h);
            s.PumpUi(10);
            s.Reset();
        }
    });
}
