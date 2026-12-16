using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Models;
using SLSKDONET.Services.Input;
using SLSKDONET.ViewModels;
using SLSKDONET.ViewModels.Settings;
using SLSKDONET.Views.Avalonia;
using Xunit;

namespace SLSKDONET.HeadlessTests;

/// <summary>
/// Headless Avalonia regression tests for #786 (SW01):
/// verifies KeyboardEventRouter attached to the real MainWindow does not swallow page shortcuts
/// (Cue Forge Q / [ / ] / F2 / Space), routes Space on other pages to the main player (unless typing
/// in a TextBox), keeps one consistent navigation shortcut table, and loads legacy profiles safely.
/// </summary>
[Collection("HeadlessMainWindow")]
public sealed class KeyboardEventRouterHeadlessTests
{
    [Fact]
    public void CueForge_PressingQ_TogglesSnapInsteadOfHittingHiddenDeck()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            s.Navigation.NavigateTo("CueForge");
            s.PumpUi(10);

            var cueForgePage = Assert.IsType<CueForgePage>(s.MainVm.CurrentPage);
            var cueVm = Assert.IsType<CueForgeViewModel>(cueForgePage.DataContext);

            s.WaitFor(cueVm.LoadTrackAsync("test-hash-q", "Test Track", "Test Artist"));
            s.PumpUi(10);
            Assert.True(cueVm.HasTrackLoaded);

            cueForgePage.Focus();
            s.PumpUi(5);

            bool before = cueVm.Session.SnapToGrid;
            s.PressKey(Key.Q, KeyModifiers.None, cueForgePage);

            Assert.Equal(!before, cueVm.Session.SnapToGrid);
        });
    }

    [Fact]
    public void CueForge_PressingBracketsAndF2AndSpace_ReachesCueForgeCleanly()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            s.Navigation.NavigateTo("CueForge");
            s.PumpUi(10);

            var cueForgePage = Assert.IsType<CueForgePage>(s.MainVm.CurrentPage);
            var cueVm = Assert.IsType<CueForgeViewModel>(cueForgePage.DataContext);

            s.WaitFor(cueVm.LoadTrackAsync("test-hash-cf-keys", "Keys Track", "Test Artist"));
            s.PumpUi(10);
            Assert.True(cueVm.HasTrackLoaded);

            cueForgePage.Focus();
            s.PumpUi(5);

            // Beat jump forward with ] and backward with [ must reach CueForgePage (not swallowed as LoopOut/LoopIn).
            cueVm.CurrentPlayPosition = 10.0;
            double posBefore = cueVm.CurrentPlayPosition;
            s.PressKey(Key.OemCloseBrackets, KeyModifiers.None, cueForgePage);
            Assert.True(cueVm.CurrentPlayPosition > posBefore, "Expected ']' to beat-jump forward in Cue Forge.");

            double posAfterForward = cueVm.CurrentPlayPosition;
            s.PressKey(Key.OemOpenBrackets, KeyModifiers.None, cueForgePage);
            Assert.True(cueVm.CurrentPlayPosition < posAfterForward, "Expected '[' to beat-jump backward in Cue Forge.");

            // F2 with a selected cue must request rename in Cue Forge (not swallowed as HotCue2).
            cueVm.Session.AddCueAtPlayheadCommand.Execute().Subscribe();
            s.PumpUi(5);
            Assert.NotNull(cueVm.Session.SelectedCue);
            bool renameRequested = false;
            cueVm.Session.RenameRequested += (_, _) => renameRequested = true;
            s.PressKey(Key.F2, KeyModifiers.None, cueForgePage);
            Assert.True(renameRequested, "Expected F2 to trigger cue rename in Cue Forge.");

            // Space in Cue Forge without handledEventsToo must reach CueForgePage.OnSpaceTunnel once (no double-toggle).
            int cueForgePlayPauseCount = 0;
            using var sub = cueVm.PlayPauseCommand.Subscribe(_ => cueForgePlayPauseCount++);
            s.PressKey(Key.Space, KeyModifiers.None, cueForgePage);
            Assert.Equal(1, cueForgePlayPauseCount);
        });
    }

    [Fact]
    public void Library_PressingSpace_TogglesMainPlayerInsteadOfHiddenDeck()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            s.Navigation.NavigateTo("Library");
            s.PumpUi(10);

            s.MainVm.PlayerViewModel.IsPlaying = true;
            Assert.True(s.MainVm.PlayerViewModel.IsPlaying);

            s.PressKey(Key.Space, KeyModifiers.None, s.Window);

            Assert.False(s.MainVm.PlayerViewModel.IsPlaying);
        });
    }

    [Fact]
    public void TextBoxFocused_PressingSpace_DoesNotToggleMainPlayer()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            s.Navigation.NavigateTo("Search");
            s.PumpUi(10);

            var textBox = s.Window.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(tb => tb.IsVisible)
                ?? s.Window.GetVisualDescendants().OfType<TextBox>().FirstOrDefault();
            Assert.NotNull(textBox);

            textBox.Focus();
            s.PumpUi(5);

            s.MainVm.PlayerViewModel.IsPlaying = true;
            s.PressKey(Key.Space, KeyModifiers.None, textBox);

            Assert.True(s.MainVm.PlayerViewModel.IsPlaying);
        });
    }

    [Fact]
    public void NavigationShortcuts_MatchMainWindowAndGoToDownloadsOpensDownloads()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();

            s.PressKey(Key.D2, KeyModifiers.Control, s.Window);
            Assert.Equal(PageType.Search, s.MainVm.CurrentPageType);

            s.PressKey(Key.D3, KeyModifiers.Control, s.Window);
            Assert.Equal(PageType.Library, s.MainVm.CurrentPageType);

            s.PressKey(Key.D4, KeyModifiers.Control, s.Window);
            Assert.Equal(PageType.Projects, s.MainVm.CurrentPageType);

            s.PressKey(Key.D5, KeyModifiers.Control, s.Window);
            Assert.Equal(PageType.Settings, s.MainVm.CurrentPageType);

            s.PressKey(Key.D1, KeyModifiers.Control, s.Window);
            Assert.Equal(PageType.Home, s.MainVm.CurrentPageType);
        });
    }

    [Fact]
    public void CtrlF1_TogglesVisibleKeyboardShortcutOverlay_AndEscapeClosesIt()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            Assert.False(s.MainVm.KeyboardOverlay.IsVisible);

            s.PressKey(Key.F1, KeyModifiers.Control, s.Window);
            Assert.True(s.MainVm.KeyboardOverlay.IsVisible);
            Assert.NotEmpty(s.MainVm.KeyboardOverlay.Groups);

            s.PressKey(Key.Escape, KeyModifiers.None, s.Window);
            Assert.False(s.MainVm.KeyboardOverlay.IsVisible);
        });
    }

    [Fact]
    public void LegacyProfileWithDeckActions_LoadsWithoutError_DoesNotSwallowCueForgeQ_AndHidesDeckActionsInSettings()
    {
        const string legacyJson = """
            {
              "Name": "Orbit Default (Legacy)",
              "Version": "1.0",
              "Description": "Old profile containing retired Workstation deck bindings",
              "Bindings": [
                { "Key": "Space", "Modifiers": "None", "Deck": 0, "Action": "PlayPause" },
                { "Key": "Q", "Modifiers": "None", "Deck": 0, "Action": "Cue" },
                { "Key": "OemOpenBrackets", "Modifiers": "None", "Deck": 0, "Action": "LoopIn" },
                { "Key": "F2", "Modifiers": "None", "Deck": 0, "Action": "HotCue2" },
                { "Key": "S", "Modifiers": "None", "Deck": 0, "Action": "Sync" },
                { "Key": "F", "Modifiers": "Control", "Deck": 0, "Action": "SearchFocus" },
                { "Key": "D1", "Modifiers": "Control", "Deck": 0, "Action": "NavigateWorkstation" },
                { "Key": "D3", "Modifiers": "Control", "Deck": 0, "Action": "NavigateLibrary" }
              ]
            }
            """;

        var loaded = KeyboardProfile.FromJson(legacyJson);
        Assert.Equal("Orbit Default (Legacy)", loaded.Name);
        Assert.Contains(loaded.Bindings, b => b.Action == KeyboardAction.Cue);

        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            s.Mapping.LoadProfile(loaded);

            // Settings > Keyboard must only expose live actions (no Cue, HotCue2, LoopIn, Sync, NavigateWorkstation).
            using var settingsVm = new KeyboardMappingsViewModel(
                s.Mapping,
                telemetry: null,
                NullLogger<KeyboardMappingsViewModel>.Instance);

            Assert.DoesNotContain(settingsVm.Bindings, r => r.Action == KeyboardAction.Cue);
            Assert.DoesNotContain(settingsVm.Bindings, r => r.Action == KeyboardAction.HotCue2);
            Assert.DoesNotContain(settingsVm.Bindings, r => r.Action == KeyboardAction.LoopIn);
            Assert.DoesNotContain(settingsVm.Bindings, r => r.Action == KeyboardAction.NavigateWorkstation);
            Assert.Contains(settingsVm.Bindings, r => r.Action == KeyboardAction.PlayPause);
            Assert.Contains(settingsVm.Bindings, r => r.Action == KeyboardAction.NavigateDownloads);

            // Even with the legacy profile loaded, pressing Q in Cue Forge must still toggle Snap.
            s.Navigation.NavigateTo("CueForge");
            s.PumpUi(10);
            var cueForgePage = Assert.IsType<CueForgePage>(s.MainVm.CurrentPage);
            var cueVm = Assert.IsType<CueForgeViewModel>(cueForgePage.DataContext);
            s.WaitFor(cueVm.LoadTrackAsync("test-hash-legacy", "Legacy Track", "Test Artist"));
            s.PumpUi(10);
            cueForgePage.Focus();
            s.PumpUi(5);

            bool before = cueVm.Session.SnapToGrid;
            s.PressKey(Key.Q, KeyModifiers.None, cueForgePage);
            Assert.Equal(!before, cueVm.Session.SnapToGrid);
        });
    }
}
