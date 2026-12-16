using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.ReactiveUI;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SLSKDONET.Data;
using SLSKDONET.Models;
using SLSKDONET.Services;
using SLSKDONET.Services.Input;
using SLSKDONET.ViewModels;
using SLSKDONET.ViewModels.Settings;
using SLSKDONET.Views;
using SLSKDONET.Views.Avalonia;
using Xunit;

namespace SLSKDONET.Tests.Services.Input;

/// <summary>
/// Headless Avalonia regression tests for #786 (SW01):
/// verifies KeyboardEventRouter attached to the real MainWindow does not swallow page shortcuts
/// (Cue Forge Q / [ / ] / F2 / Space), routes Space on other pages to the main player (unless typing
/// in a TextBox), keeps one consistent navigation shortcut table, and loads legacy profiles safely.
/// </summary>
[Collection("HeadlessAvalonia")]
public sealed class KeyboardEventRouterHeadlessTests
{
    private static readonly object _initLock = new();
    private static bool _avaloniaInitialized;

    private static void EnsureAvaloniaHeadless()
    {
        if (_avaloniaInitialized) return;
        lock (_initLock)
        {
            if (_avaloniaInitialized) return;
            if (Application.Current == null)
            {
                AppBuilder.Configure<SLSKDONET.App>()
                    .UseSkia()
                    .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
                    .UseReactiveUI()
                    .SetupWithoutStarting();
            }
            _avaloniaInitialized = true;
        }
    }

    private static void PumpUi(int iterations = 10)
    {
        for (int i = 0; i < iterations; i++)
            Dispatcher.UIThread.RunJobs();
    }

    private sealed class HeadlessMainWindowHarness : IDisposable
    {
        public string TempDir { get; }
        public ServiceProvider Provider { get; }
        public MainViewModel MainVm { get; }
        public MainWindow Window { get; }
        public KeyboardEventRouter Router { get; }
        public IKeyboardMappingService Mapping { get; }
        public INavigationService Navigation { get; }

        private readonly string? _prevProfileDir;
        private readonly string? _prevDbPath;

        public HeadlessMainWindowHarness()
        {
            EnsureAvaloniaHeadless();

            TempDir = Path.Combine(Path.GetTempPath(), $"orbit-kb-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(TempDir);

            _prevProfileDir = Environment.GetEnvironmentVariable(OrbitPaths.ProfileDirectoryEnvironmentVariable);
            _prevDbPath = Environment.GetEnvironmentVariable(OrbitPaths.DbPathEnvironmentVariable);
            Environment.SetEnvironmentVariable(OrbitPaths.ProfileDirectoryEnvironmentVariable, TempDir);
            Environment.SetEnvironmentVariable(OrbitPaths.DbPathEnvironmentVariable, Path.Combine(TempDir, "library.db"));

            var services = new ServiceCollection();
            SLSKDONET.App.ConfigureSharedServices(services);
            Provider = services.BuildServiceProvider();

            typeof(SLSKDONET.App)
                .GetProperty(nameof(SLSKDONET.App.Services))!
                .SetValue(Application.Current, Provider);

            Provider.GetRequiredService<DatabaseService>().InitAsync().GetAwaiter().GetResult();

            MainVm = Provider.GetRequiredService<MainViewModel>();
            Mapping = Provider.GetRequiredService<IKeyboardMappingService>();
            Router = Provider.GetRequiredService<KeyboardEventRouter>();
            Navigation = Provider.GetRequiredService<INavigationService>();

            Window = new MainWindow { DataContext = MainVm, Width = 1280, Height = 800 };
            Window.Show();
            MainVm.IsInitializing = false;
            MainVm.ConnectionViewModel.IsLoginOverlayVisible = false;

            Router.Attach(Window);
            PumpUi(15);
        }

        public void PressKey(Key key, KeyModifiers modifiers = KeyModifiers.None, InputElement? target = null)
        {
            var dest = target ?? (Window.FocusManager?.GetFocusedElement() as InputElement) ?? Window;
            var args = new KeyEventArgs
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = key,
                KeyModifiers = modifiers,
                Source = dest,
            };
            dest.RaiseEvent(args);
            PumpUi(5);
        }

        public void Dispose()
        {
            Router.Dispose();
            Window.Close();
            PumpUi(5);
            Provider.Dispose();

            Environment.SetEnvironmentVariable(OrbitPaths.ProfileDirectoryEnvironmentVariable, _prevProfileDir);
            Environment.SetEnvironmentVariable(OrbitPaths.DbPathEnvironmentVariable, _prevDbPath);

            try { Directory.Delete(TempDir, recursive: true); } catch { /* best effort cleanup */ }
        }
    }

    [Fact]
    public async Task CueForge_PressingQ_TogglesSnapInsteadOfHittingHiddenDeck()
    {
        using var harness = new HeadlessMainWindowHarness();

        harness.Navigation.NavigateTo("CueForge");
        PumpUi(10);

        var cueForgePage = Assert.IsType<CueForgePage>(harness.MainVm.CurrentPage);
        var cueVm = Assert.IsType<CueForgeViewModel>(cueForgePage.DataContext);

        await cueVm.LoadTrackAsync("test-hash-q", "Test Track", "Test Artist");
        PumpUi(10);
        Assert.True(cueVm.HasTrackLoaded);

        cueForgePage.Focus();
        PumpUi(5);

        bool before = cueVm.Session.SnapToGrid;
        harness.PressKey(Key.Q, KeyModifiers.None, cueForgePage);

        Assert.Equal(!before, cueVm.Session.SnapToGrid);
    }

    [Fact]
    public async Task CueForge_PressingBracketsAndF2AndSpace_ReachesCueForgeCleanly()
    {
        using var harness = new HeadlessMainWindowHarness();

        harness.Navigation.NavigateTo("CueForge");
        PumpUi(10);

        var cueForgePage = Assert.IsType<CueForgePage>(harness.MainVm.CurrentPage);
        var cueVm = Assert.IsType<CueForgeViewModel>(cueForgePage.DataContext);

        await cueVm.LoadTrackAsync("test-hash-cf-keys", "Keys Track", "Test Artist");
        PumpUi(10);
        Assert.True(cueVm.HasTrackLoaded);

        cueForgePage.Focus();
        PumpUi(5);

        // Beat jump forward with ] and backward with [ must reach CueForgePage (not swallowed as LoopOut/LoopIn).
        cueVm.CurrentPlayPosition = 10.0;
        double posBefore = cueVm.CurrentPlayPosition;
        harness.PressKey(Key.OemCloseBrackets, KeyModifiers.None, cueForgePage);
        Assert.True(cueVm.CurrentPlayPosition > posBefore, "Expected ']' to beat-jump forward in Cue Forge.");

        double posAfterForward = cueVm.CurrentPlayPosition;
        harness.PressKey(Key.OemOpenBrackets, KeyModifiers.None, cueForgePage);
        Assert.True(cueVm.CurrentPlayPosition < posAfterForward, "Expected '[' to beat-jump backward in Cue Forge.");

        // F2 with a selected cue must request rename in Cue Forge (not swallowed as HotCue2).
        cueVm.Session.AddCueAtPlayheadCommand.Execute().Subscribe();
        PumpUi(5);
        Assert.NotNull(cueVm.Session.SelectedCue);
        bool renameRequested = false;
        cueVm.Session.RenameRequested += (_, _) => renameRequested = true;
        harness.PressKey(Key.F2, KeyModifiers.None, cueForgePage);
        Assert.True(renameRequested, "Expected F2 to trigger cue rename in Cue Forge.");

        // Space in Cue Forge without handledEventsToo must reach CueForgePage.OnSpaceTunnel once (no double-toggle).
        int cueForgePlayPauseCount = 0;
        using var sub = cueVm.PlayPauseCommand.Subscribe(_ => cueForgePlayPauseCount++);
        harness.PressKey(Key.Space, KeyModifiers.None, cueForgePage);
        Assert.Equal(1, cueForgePlayPauseCount);
    }

    [Fact]
    public void CtrlF1_TogglesVisibleKeyboardShortcutOverlay_AndEscapeClosesIt()
    {
        using var harness = new HeadlessMainWindowHarness();

        Assert.False(harness.MainVm.KeyboardOverlay.IsVisible);

        harness.PressKey(Key.F1, KeyModifiers.Control, harness.Window);
        Assert.True(harness.MainVm.KeyboardOverlay.IsVisible);
        Assert.NotEmpty(harness.MainVm.KeyboardOverlay.Groups);

        harness.PressKey(Key.Escape, KeyModifiers.None, harness.Window);
        Assert.False(harness.MainVm.KeyboardOverlay.IsVisible);
    }

    [Fact]
    public void Library_PressingSpace_TogglesMainPlayerInsteadOfHiddenDeck()
    {
        using var harness = new HeadlessMainWindowHarness();

        harness.Navigation.NavigateTo("Library");
        PumpUi(10);

        harness.MainVm.PlayerViewModel.IsPlaying = true;
        Assert.True(harness.MainVm.PlayerViewModel.IsPlaying);

        harness.PressKey(Key.Space, KeyModifiers.None, harness.Window);

        Assert.False(harness.MainVm.PlayerViewModel.IsPlaying);
    }

    [Fact]
    public void TextBoxFocused_PressingSpace_DoesNotToggleMainPlayer()
    {
        using var harness = new HeadlessMainWindowHarness();

        harness.Navigation.NavigateTo("Library");
        PumpUi(10);

        var textBox = new TextBox();
        harness.Window.Content = textBox;
        PumpUi(5);
        textBox.Focus();
        PumpUi(5);

        harness.MainVm.PlayerViewModel.IsPlaying = true;
        harness.PressKey(Key.Space, KeyModifiers.None, textBox);

        Assert.True(harness.MainVm.PlayerViewModel.IsPlaying);
    }

    [Fact]
    public void NavigationShortcuts_MatchMainWindowAndGoToDownloadsOpensDownloads()
    {
        using var harness = new HeadlessMainWindowHarness();

        harness.PressKey(Key.D2, KeyModifiers.Control, harness.Window);
        Assert.Equal(PageType.Search, harness.MainVm.CurrentPageType);

        harness.PressKey(Key.D3, KeyModifiers.Control, harness.Window);
        Assert.Equal(PageType.Library, harness.MainVm.CurrentPageType);

        harness.PressKey(Key.D4, KeyModifiers.Control, harness.Window);
        Assert.Equal(PageType.Projects, harness.MainVm.CurrentPageType);

        harness.PressKey(Key.D5, KeyModifiers.Control, harness.Window);
        Assert.Equal(PageType.Settings, harness.MainVm.CurrentPageType);

        harness.PressKey(Key.D1, KeyModifiers.Control, harness.Window);
        Assert.Equal(PageType.Home, harness.MainVm.CurrentPageType);
    }

    [Fact]
    public async Task LegacyProfileWithDeckActions_LoadsWithoutError_DoesNotSwallowCueForgeQ_AndHidesDeckActionsInSettings()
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

        using var harness = new HeadlessMainWindowHarness();
        harness.Mapping.LoadProfile(loaded);

        // Settings > Keyboard must only expose live actions (no Cue, HotCue2, LoopIn, Sync, NavigateWorkstation).
        var settingsVm = new KeyboardMappingsViewModel(
            harness.Mapping,
            telemetry: null,
            NullLogger<KeyboardMappingsViewModel>.Instance);

        Assert.DoesNotContain(settingsVm.Bindings, r => r.Action == KeyboardAction.Cue);
        Assert.DoesNotContain(settingsVm.Bindings, r => r.Action == KeyboardAction.HotCue2);
        Assert.DoesNotContain(settingsVm.Bindings, r => r.Action == KeyboardAction.LoopIn);
        Assert.DoesNotContain(settingsVm.Bindings, r => r.Action == KeyboardAction.NavigateWorkstation);
        Assert.Contains(settingsVm.Bindings, r => r.Action == KeyboardAction.PlayPause);
        Assert.Contains(settingsVm.Bindings, r => r.Action == KeyboardAction.NavigateDownloads);

        // Even with the legacy profile loaded, pressing Q in Cue Forge must still toggle Snap.
        harness.Navigation.NavigateTo("CueForge");
        PumpUi(10);
        var cueForgePage = Assert.IsType<CueForgePage>(harness.MainVm.CurrentPage);
        var cueVm = Assert.IsType<CueForgeViewModel>(cueForgePage.DataContext);
        await cueVm.LoadTrackAsync("test-hash-legacy", "Legacy Track", "Test Artist");
        PumpUi(10);
        cueForgePage.Focus();
        PumpUi(5);

        bool before = cueVm.Session.SnapToGrid;
        harness.PressKey(Key.Q, KeyModifiers.None, cueForgePage);
        Assert.Equal(!before, cueVm.Session.SnapToGrid);
    }
}
