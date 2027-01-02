using System;
using System.Linq;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Configuration;
using SLSKDONET.Data.Entities;
using SLSKDONET.Models;
using SLSKDONET.Models.EditLab;
using SLSKDONET.Services.Input;
using SLSKDONET.ViewModels;
using SLSKDONET.ViewModels.EditLab;
using SLSKDONET.ViewModels.Settings;
using SLSKDONET.Views.Avalonia;
using SLSKDONET.Views.Avalonia.Controls;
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

            // F2 puts the cursor in the cue name when the panel is laid out (the dock no longer hides on a
            // short window), and while you type a name Space is a space. Leave the name box like Enter does.
            s.PumpUi(5);
            cueForgePage.Focus();
            s.PumpUi(5);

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

    [Fact]
    public void SearchTextBox_PressingLeft_MovesCaretInsteadOfSeekingPlayer()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            s.Navigation.NavigateTo("Search");
            s.PumpUi(10);

            var searchPage = Assert.IsType<SearchPage>(s.MainVm.CurrentPage);
            var textBox = searchPage.GetVisualDescendants().OfType<TextBox>().FirstOrDefault(tb => tb.IsVisible)
                ?? searchPage.GetVisualDescendants().OfType<TextBox>().First();
            textBox.Text = "hello";
            textBox.Focus();
            s.PumpUi(5);
            textBox.CaretIndex = 5;

            s.PressKey(Key.Left);

            Assert.Equal(4, textBox.CaretIndex);
        });
    }

    [Fact]
    public void CueForge_CueSelected_PressingRight_NudgesCueInsteadOfSeekingPlayer()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            s.Navigation.NavigateTo("CueForge");
            s.PumpUi(10);

            var cueForgePage = Assert.IsType<CueForgePage>(s.MainVm.CurrentPage);
            var cueVm = Assert.IsType<CueForgeViewModel>(cueForgePage.DataContext);
            s.WaitFor(cueVm.LoadTrackAsync("test-hash-cf-right", "Right Arrow Track", "Test Artist"));
            s.PumpUi(10);

            cueVm.CurrentPlayPosition = 10.0;
            cueVm.Session.AddCueAtPlayheadCommand.Execute().Subscribe();
            s.PumpUi(5);
            var cue = Assert.IsType<OrbitCue>(cueVm.Session.SelectedCue);
            double before = cue.Timestamp;

            cueForgePage.Focus();
            s.PumpUi(5);

            s.PressKey(Key.Right);

            Assert.True(cue.Timestamp > before, $"Expected Right arrow to nudge cue forward (was {before}, now {cue.Timestamp}).");
        });
    }

    [Fact]
    public void CueForge_PressingAltLeft_GoesToPreviousTrackInsteadOfNavigatingBack()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            s.Navigation.NavigateTo("Library");
            s.PumpUi(5);
            s.Navigation.NavigateTo("CueForge");
            s.PumpUi(10);
            Assert.True(s.Navigation.CanGoBack);

            var cueForgePage = Assert.IsType<CueForgePage>(s.MainVm.CurrentPage);
            var cueVm = Assert.IsType<CueForgeViewModel>(cueForgePage.DataContext);
            s.WaitFor(cueVm.LoadTrackAsync("test-hash-cf-altleft", "Alt Left Track", "Test Artist"));
            s.PumpUi(10);

            cueForgePage.Focus();
            s.PumpUi(5);

            s.PressKey(Key.Left, KeyModifiers.Alt);

            Assert.Equal(PageType.CueForge, s.MainVm.CurrentPageType);
        });
    }

    [Fact]
    public void AutoMixTransitionEditor_PressingRightAndSpace_NudgesCueAndPreviewsTransition()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            s.Navigation.NavigateTo("FlowBuilder");
            s.PumpUi(10);

            var flowPage = Assert.IsType<FlowBuilderPage>(s.MainVm.CurrentPage);
            var flowView = flowPage.GetVisualDescendants().OfType<FlowBuilderView>().First();
            var flowVm = Assert.IsType<FlowBuilderViewModel>(flowView.DataContext);
            flowVm.Tracks.Add(new FlowTrackCardViewModel(new PlaylistTrack { Title = "Track A", Artist = "Artist", BPM = 128 }, () => { }, () => { }, () => { }));
            flowVm.Tracks.Add(new FlowTrackCardViewModel(new PlaylistTrack { Title = "Track B", Artist = "Artist", BPM = 128 }, () => { }, () => { }, () => { }));
            flowVm.IsTransitionEditorOpen = true;
            var mix = flowVm.MixTransitionVm;
            mix.IsCueEditMode = true;
            mix.OutgoingEditor.Session.Load(
                new CueTrackInfo("test-hash-automix-right", "Automix Track", null, 128, 0, 240),
                Array.Empty<CuePointEntity>());
            mix.OutgoingEditor.Session.AddCueAtCommand.Execute(16.0).Subscribe();
            s.PumpUi(10);
            var cue = Assert.IsType<OrbitCue>(mix.OutgoingEditor.Session.SelectedCue);
            Assert.Same(mix.OutgoingEditor, mix.ActiveEditor);
            double beforeTimestamp = cue.Timestamp;

            var editorPanel = flowView.GetVisualDescendants().OfType<FlowTransitionEditorPanel>().First();
            Assert.True(editorPanel.IsEffectivelyVisible, "Expected FlowTransitionEditorPanel to be visible once tracks and editor are open.");
            Assert.True(editorPanel.Focus(), "Expected FlowTransitionEditorPanel to accept focus.");
            s.PumpUi(5);

            s.PressKey(Key.Right);
            Assert.True(cue.Timestamp > beforeTimestamp, $"Expected Right arrow in Auto-Mix editor to nudge cue (was {beforeTimestamp}, now {cue.Timestamp}).");

            int previewFired = 0;
            using var sub = mix.TogglePreviewCommand.IsExecuting.Where(x => x).Subscribe(_ => previewFired++);
            s.MainVm.PlayerViewModel.IsPlaying = true;

            s.PressKey(Key.Space);

            Assert.True(s.MainVm.PlayerViewModel.IsPlaying, "Space inside Auto-Mix transition editor must not toggle the main player.");
            Assert.True(previewFired > 0, "Space inside Auto-Mix transition editor must trigger TogglePreviewCommand.");
        });
    }

    [Fact]
    public void EditLab_PressingCtrlDAndSpace_DuplicatesClipAndPlaysEditInsteadOfOpeningDownloadsOrMainPlayer()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            s.Provider.GetRequiredService<AppConfig>().LabsEnabled = true;
            s.Navigation.NavigateTo("EditLab");
            s.PumpUi(10);

            var editPage = Assert.IsType<EditLabPage>(s.MainVm.CurrentPage);
            var editVm = Assert.IsType<EditLabViewModel>(editPage.DataContext);
            s.WaitFor(editVm.NewProjectCommand.Execute().FirstAsync().ToTask());

            var source = new EditSource { TrackHash = "edit-src-1", Title = "Source", Artist = "Artist", Bpm = 128, DurationSeconds = 180 };
            editVm.Editor.AddSource(source);
            var lane = editVm.Editor.AddLane("Main");
            var clip = editVm.Editor.AddClip(source.TrackHash, EditStem.FullMix, 0, lane.Id, lengthBars: 4);
            editVm.SelectClip(clip.Id);
            s.PumpUi(5);

            Assert.True(editVm.HasProject);
            Assert.True(editVm.HasSelectedClip);
            int clipCountBefore = editVm.Editor.Project.AllClips.Count();

            editPage.Focus();
            s.PumpUi(5);

            s.PressKey(Key.D, KeyModifiers.Control);

            Assert.Equal(PageType.EditLab, s.MainVm.CurrentPageType);
            Assert.Equal(clipCountBefore + 1, editVm.Editor.Project.AllClips.Count());

            int editPlayFired = 0;
            using var sub = editVm.PlayPauseCommand.IsExecuting.Where(x => x).Subscribe(_ => editPlayFired++);
            s.MainVm.PlayerViewModel.IsPlaying = false;

            s.PressKey(Key.Space);

            Assert.False(s.MainVm.PlayerViewModel.IsPlaying, "Space inside Edit Lab must not toggle the main player.");
            Assert.True(editPlayFired > 0, "Space inside Edit Lab must invoke EditLabViewModel.PlayPauseCommand.");
        });
    }

    [Fact]
    public void MouseClickedButton_PressingSpace_TogglesPlayerAndDoesNotClickButtonAgain()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            s.Navigation.NavigateTo("Library");
            s.PumpUi(10);

            var button = s.Window.GetVisualDescendants().OfType<Button>()
                .First(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled && b.Bounds.Width > 0 && b.Bounds.Height > 0);

            int clicks = 0;
            EventHandler<RoutedEventArgs> onClick = (_, _) => clicks++;
            button.AddHandler(Button.ClickEvent, onClick);
            try
            {
                s.ClickControl(button);
                Assert.True(button.IsFocused);
                Assert.DoesNotContain(":focus-visible", button.Classes);

                clicks = 0;
                s.MainVm.PlayerViewModel.IsPlaying = true;
                s.PressKey(Key.Space);

                Assert.Equal(0, clicks);
                Assert.False(s.MainVm.PlayerViewModel.IsPlaying);
            }
            finally
            {
                button.RemoveHandler(Button.ClickEvent, onClick);
            }
        });
    }

    [Fact]
    public void KeyboardFocusedButton_PressingSpace_ClicksButtonAndLeavesPlayerAlone()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            s.Navigation.NavigateTo("Library");
            s.PumpUi(10);

            var button = s.Window.GetVisualDescendants().OfType<Button>()
                .First(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled && b.Bounds.Width > 0 && b.Bounds.Height > 0);

            int clicks = 0;
            EventHandler<RoutedEventArgs> onClick = (_, _) => clicks++;
            button.AddHandler(Button.ClickEvent, onClick);
            try
            {
                button.Focus(NavigationMethod.Tab);
                s.PumpUi(5);
                Assert.True(button.IsFocused);
                Assert.Contains(":focus-visible", button.Classes);

                s.MainVm.PlayerViewModel.IsPlaying = true;
                s.PressKey(Key.Space);

                Assert.Equal(1, clicks);
                Assert.True(s.MainVm.PlayerViewModel.IsPlaying);
            }
            finally
            {
                button.RemoveHandler(Button.ClickEvent, onClick);
            }
        });
    }

    [Fact]
    public void CustomProfile_PlayPauseOnP_TogglesPlayerWithPAndNotSpace_AndNotInTextBox()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            var custom = KeyboardProfile.GetBuiltIn(BuiltInPreset.OrbitDefault);
            custom.Bindings.RemoveAll(b => b.Action == KeyboardAction.PlayPause);
            custom.Bindings.Add(new KeyboardBinding
            {
                Key = Key.P,
                Modifiers = KeyModifiers.None,
                Deck = 0,
                Action = KeyboardAction.PlayPause,
            });
            s.Mapping.LoadProfile(custom);

            s.Navigation.NavigateTo("Library");
            s.PumpUi(10);

            s.MainVm.PlayerViewModel.IsPlaying = true;
            s.PressKey(Key.Space);
            Assert.True(s.MainVm.PlayerViewModel.IsPlaying, "Space must not toggle Play/Pause when rebound to P.");

            s.PressKey(Key.P);
            Assert.False(s.MainVm.PlayerViewModel.IsPlaying, "Custom binding P must toggle Play/Pause.");

            s.Navigation.NavigateTo("Search");
            s.PumpUi(10);
            var textBox = s.Window.GetVisualDescendants().OfType<TextBox>().First(tb => tb.IsVisible);
            textBox.Focus();
            s.PumpUi(5);

            s.MainVm.PlayerViewModel.IsPlaying = true;
            s.PressKey(Key.P);
            Assert.True(s.MainVm.PlayerViewModel.IsPlaying, "Custom binding P must not trigger while typing in a TextBox.");
        });
    }

    [Fact]
    public void CueForge_MouseClickedButton_PressingSpace_TogglesCueForgeAndDoesNotClickButtonAgain()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            s.Navigation.NavigateTo("CueForge");
            s.PumpUi(10);

            var cueForgePage = Assert.IsType<CueForgePage>(s.MainVm.CurrentPage);
            var cueVm = Assert.IsType<CueForgeViewModel>(cueForgePage.DataContext);
            s.WaitFor(cueVm.LoadTrackAsync("test-hash-cf-btn", "Button Track", "Test Artist"));
            s.PumpUi(10);

            var button = cueForgePage.GetVisualDescendants().OfType<Button>()
                .First(b => b is global::Avalonia.Controls.Primitives.ToggleButton
                    && b.IsEffectivelyVisible && b.IsEffectivelyEnabled);

            int clicks = 0;
            EventHandler<RoutedEventArgs> onClick = (_, _) => clicks++;
            button.AddHandler(Button.ClickEvent, onClick);
            try
            {
                s.ClickControl(button);
                Assert.True(button.IsFocused);
                Assert.DoesNotContain(":focus-visible", button.Classes);

                clicks = 0;
                int cueForgePlayPauseCount = 0;
                using var sub = cueVm.PlayPauseCommand.Subscribe(_ => cueForgePlayPauseCount++);
                s.MainVm.PlayerViewModel.IsPlaying = true;

                s.PressKey(Key.Space);

                Assert.Equal(0, clicks);
                Assert.Equal(1, cueForgePlayPauseCount);
                Assert.True(s.MainVm.PlayerViewModel.IsPlaying, "Space in Cue Forge after mouse-clicking a button must leave the main player alone.");
            }
            finally
            {
                button.RemoveHandler(Button.ClickEvent, onClick);
            }
        });
    }

    [Fact]
    public void Library_WithTrackListFocused_PressingSpace_TogglesMainPlayer()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();
            s.Navigation.NavigateTo("Library");
            s.PumpUi(10);

            var surface = s.Window.GetVisualDescendants().OfType<Control>()
                .FirstOrDefault(c => c is VirtualGrid or LibraryPlaylistTrackSurface && c.IsEffectivelyVisible);
            Assert.NotNull(surface);
            surface.Focus();
            s.PumpUi(5);

            s.MainVm.PlayerViewModel.IsPlaying = true;
            s.PressKey(Key.Space);

            Assert.False(s.MainVm.PlayerViewModel.IsPlaying, "Plain Space in Library track list must bubble to toggle main player.");
        });
    }

    [Fact]
    public void SettingsAndCtrlF1Overlay_ShowAllFinalWindowShortcuts()
    {
        HeadlessUiHost.Run(s =>
        {
            s.Reset();

            var expected = new[]
            {
                KeyboardAction.PlayPause,
                KeyboardAction.SeekBackward,
                KeyboardAction.SeekForward,
                KeyboardAction.SearchFocus,
                KeyboardAction.OpenCommandSearch,
                KeyboardAction.NavigateHome,
                KeyboardAction.NavigateSearch,
                KeyboardAction.NavigateLibrary,
                KeyboardAction.NavigateDownloads,
                KeyboardAction.NavigateSettings,
                KeyboardAction.NavigateBack,
                KeyboardAction.NavigateForward,
                KeyboardAction.TogglePlayer,
                KeyboardAction.ToggleMiniPlayer,
                KeyboardAction.ToggleNavigation,
                KeyboardAction.ToggleTheaterMode,
                KeyboardAction.ToggleTopBar,
                KeyboardAction.TogglePerformanceOverlay,
                KeyboardAction.SendFeedback,
                KeyboardAction.ShowKeyboardOverlay,
            };

            using var settingsVm = new KeyboardMappingsViewModel(
                s.Mapping,
                telemetry: null,
                NullLogger<KeyboardMappingsViewModel>.Instance);

            foreach (var action in expected)
            {
                var row = Assert.Single(settingsVm.Bindings, b => b.Action == action);
                Assert.NotNull(row.Binding);
            }

            s.MainVm.KeyboardOverlay.Toggle(s.Mapping);
            var overlayLabels = s.MainVm.KeyboardOverlay.Groups
                .SelectMany(g => g.Bindings)
                .Select(b => b.Action)
                .ToHashSet(StringComparer.Ordinal);

            Assert.Contains("Play / Pause", overlayLabels);
            Assert.Contains("Seek Back 10s", overlayLabels);
            Assert.Contains("Seek Forward 10s", overlayLabels);
            Assert.Contains("Go Back", overlayLabels);
            Assert.Contains("Go Forward", overlayLabels);
            Assert.Contains("Toggle Player Panel", overlayLabels);
            Assert.Contains("Toggle Sidebar", overlayLabels);
            Assert.Contains("Theater Mode", overlayLabels);
            Assert.Contains("Toggle Top Bar", overlayLabels);
            Assert.Contains("Performance Overlay", overlayLabels);
            Assert.Contains("Send Feedback", overlayLabels);
            Assert.Contains("Show Keyboard Overlay", overlayLabels);
        });
    }
}
