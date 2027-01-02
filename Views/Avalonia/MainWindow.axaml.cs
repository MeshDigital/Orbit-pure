using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using SLSKDONET.Configuration;
using SLSKDONET.Views;
using System;

namespace SLSKDONET.Views.Avalonia
{
    public partial class MainWindow : Window
    {
        private WindowState _preFullScreenWindowState = WindowState.Normal;
        private SystemDecorations _preFullScreenDecorations = SystemDecorations.Full;

        // Context panel resize grip: dragging left widens the panel (it sits on the right). The
        // grip moves with the panel's edge, so each delta is relative to where it is now.
        private void OnContextPanelResizeDelta(object? sender, global::Avalonia.Input.VectorEventArgs e)
        {
            // MainViewModel clamps to the window (FitContextPanelWidth), so the drag can't exceed it.
            if (DataContext is MainViewModel vm)
                vm.ContextPanelWidth = vm.ContextPanelWidth - e.Vector.X;
        }

        private void OnContextPanelResizeCompleted(object? sender, global::Avalonia.Input.VectorEventArgs e)
        {
            if (DataContext is MainViewModel vm) vm.SaveContextPanelWidth();
        }

        // A toast that leads somewhere opens it on click (the ✕ button handles its own tap).
        private void OnToastTapped(object? sender, global::Avalonia.Input.TappedEventArgs e)
        {
            if (e.Handled || sender is not Control { DataContext: SLSKDONET.ViewModels.ToastNotificationViewModel toast } || !toast.IsClickable) return;
            if (e.Source is global::Avalonia.Visual v && FindAncestor<Button>(v) != null) return;
            if (DataContext is MainViewModel vm) vm.OpenToast(toast);
            e.Handled = true;
        }

        private static T? FindAncestor<T>(global::Avalonia.Visual? v) where T : class
        {
            for (; v != null; v = global::Avalonia.VisualTree.VisualExtensions.GetVisualParent(v))
                if (v is T t) return t;
            return null;
        }

        private SLSKDONET.Services.Entertainment.IAmbientModeService? _ambientModeService;
        private DateTime _lastActivityReportUtc = DateTime.MinValue;

        private void OnHistoryMouseButton(object? sender, global::Avalonia.Input.PointerPressedEventArgs e)
        {
            if (DataContext is not MainViewModel vm) return;
            var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
            var command = kind switch
            {
                global::Avalonia.Input.PointerUpdateKind.XButton1Pressed => vm.GoBackCommand,
                global::Avalonia.Input.PointerUpdateKind.XButton2Pressed => vm.GoForwardCommand,
                _ => null,
            };
            if (command?.CanExecute(null) == true)
            {
                command.Execute(null);
                e.Handled = true;
            }
        }

        /// <summary>The page or dialog a connection button opens should not stay behind its flyout.</summary>
        private void OnConnectionActionClick(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e) =>
            ConnectionsButton.Flyout?.Hide();

        private void ReportUserActivity()
        {
            var now = DateTime.UtcNow;
            if ((now - _lastActivityReportUtc).TotalSeconds < 1) return; // pointer moves fire constantly
            _lastActivityReportUtc = now;
            _ambientModeService ??= (App.Current as App)?.Services?.GetService(typeof(SLSKDONET.Services.Entertainment.IAmbientModeService))
                as SLSKDONET.Services.Entertainment.IAmbientModeService;
            _ambientModeService?.NotifyUserActivity();
        }

        private SLSKDONET.Services.Platform.WindowsGlobalMediaKeyHook? _globalMediaKeyHook;

        public MainWindow()
        {
            InitializeComponent();
            ApplyGlass(true); // until the view model arrives with the saved setting
            MergedTitleBar.Extend(this, true);
            SearchLauncher.SizeChanged += (_, e) =>
            {
                SearchLauncherHint.IsVisible = e.NewSize.Width >= 280; // the words come before the shortcut
                // No room at all (very narrow, with a job running): no sliver of a box. Ctrl+K still opens the search.
                SearchLauncher.Opacity = e.NewSize.Width < 32 ? 0 : 1;
            };
#if DEBUG
            // Not F12: that is ORBIT's perf-overlay shortcut (DevTools on F12 opened both at once).
            this.AttachDevTools(new global::Avalonia.Input.KeyGesture(global::Avalonia.Input.Key.F12, global::Avalonia.Input.KeyModifiers.Control | global::Avalonia.Input.KeyModifiers.Shift));
#endif

            // Get config from DataContext (MainViewModel will set it)
            this.Opened += OnWindowOpened;
            this.Closing += OnWindowClosing;
            this.Closed += (_, _) =>
            {
                _globalMediaKeyHook?.Dispose();
                _globalMediaKeyHook = null;
                _mergedTitleBar?.Dispose();
                _mergedTitleBar = null;
            };

            // Responsive layout: auto-collapse navigation on small screens
            this.PropertyChanged += OnWindowPropertyChanged;

            // Global Keyboard Shortcuts
            this.KeyDown += OnKeyDown;

            // Feed user activity to Ambient Mode's idle timer (it was never told, so it always
            // thought the user was idle and kept flipping the visualizer back to Ambient).
            AddHandler(global::Avalonia.Input.InputElement.PointerMovedEvent, (_, _) => ReportUserActivity(), global::Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
            AddHandler(global::Avalonia.Input.InputElement.PointerPressedEvent, (_, _) => ReportUserActivity(), global::Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
            AddHandler(global::Avalonia.Input.InputElement.KeyDownEvent, (_, _) => ReportUserActivity(), global::Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);

            // Coming back from Windows' settings: its animation switch may have changed.
            Activated += (_, _) => { if (DataContext is MainViewModel vm) Motion.Apply(vm.IsMotionReduced); };

            // Mouse back / forward thumb buttons step through page history, like a browser.
            AddHandler(global::Avalonia.Input.InputElement.PointerPressedEvent, OnHistoryMouseButton, global::Avalonia.Interactivity.RoutingStrategies.Tunnel);

            this.DataContextChanged += (_, _) =>
            {
                if (DataContext is MainViewModel vm)
                {
                    vm.PropertyChanged -= OnMainViewModelPropertyChanged; // avoid double-subscribing if DataContext is reassigned
                    vm.PropertyChanged += OnMainViewModelPropertyChanged;
                    ApplyGlass(vm.IsGlassEnabled);
                    Motion.Apply(vm.IsMotionReduced);
                    UpdateTitleBar();
                }
            };
        }

        /// <summary>
        /// Settings → Appearance → Glass. On: ask Windows for Mica behind the translucent shell. Off, or where
        /// Windows has no Mica: the same shell brushes over a solid base, so nothing else has to change.
        /// No acrylic fallback: it shows the windows behind, which can leave the navigation text unreadable.
        /// </summary>
        private void ApplyGlass(bool enabled)
        {
            AppGlass.Apply(enabled);
            TransparencyLevelHint = enabled ? new[] { WindowTransparencyLevel.Mica } : new[] { WindowTransparencyLevel.None };
            UpdateShellBase();
        }

        private MergedTitleBar? _mergedTitleBar;

        /// <summary>Shows ORBIT's own window buttons exactly while the top bar is the title bar.</summary>
        private void UpdateTitleBar()
        {
            if (this.FindControl<Grid>("ShellRoot") is not { } root || this.FindControl<StackPanel>("CaptionButtons") is not { } buttons) return;
            var merged = IsExtendedIntoWindowDecorations && DataContext is MainViewModel { IsTopCommandBarVisible: true };
            buttons.IsVisible = merged;
            root.Classes.Set("merged", merged);
            // A maximised window hangs a few pixels over the screen edges; keep the content inside.
            root.Margin = IsExtendedIntoWindowDecorations ? OffScreenMargin : default;
            if (this.FindControl<PathIcon>("MaximizeIcon") is { } icon
                && this.TryFindResource(WindowState == WindowState.Maximized ? "icon_window_restore" : "icon_window_maximize", out var data))
                icon.Data = data as global::Avalonia.Media.Geometry;
        }

        private void OnMinimizeClick(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e) => WindowState = WindowState.Minimized;

        private void OnMaximizeClick(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e) =>
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

        private void OnCloseClick(object? sender, global::Avalonia.Interactivity.RoutedEventArgs e) => Close();

        private void OnNavMenuResizeCompleted(object? sender, global::Avalonia.Input.VectorEventArgs e)
        {
            if (DataContext is MainViewModel vm) vm.SaveNavMenuWidth();
        }

        private void UpdateShellBase()
        {
            if (ActualTransparencyLevel == WindowTransparencyLevel.Mica)
                Background = global::Avalonia.Media.Brushes.Transparent;
            else if (this.TryFindResource("BrushBg0", out var solid) && solid is global::Avalonia.Media.IBrush brush)
                Background = brush;
        }

        private void OnMainViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(MainViewModel.CurrentPage) && sender is MainViewModel currentVm)
            {
                if (currentVm.CurrentPage is Control page && page.Focusable && page.IsEffectivelyVisible)
                {
                    global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
                        if (focused is TextBox or AutoCompleteBox) return;
                        if (page.Focusable && page.IsEffectivelyVisible)
                            page.Focus();
                    }, global::Avalonia.Threading.DispatcherPriority.Input);
                }
            }

            if (e.PropertyName == nameof(MainViewModel.IsGlassEnabled) && sender is MainViewModel glassVm)
                ApplyGlass(glassVm.IsGlassEnabled);

            if (e.PropertyName == nameof(MainViewModel.IsMotionReduced) && sender is MainViewModel motionVm)
                Motion.Apply(motionVm.IsMotionReduced);

            if (e.PropertyName == nameof(MainViewModel.IsTopCommandBarVisible) && sender is MainViewModel barVm)
            {
                // Top bar hidden by its shortcut: the normal title bar comes back, so the window can still be
                // moved and closed. Zen and Theater Mode have no title bar at all.
                if (!barVm.IsZenMode) MergedTitleBar.Extend(this, barVm.IsTopCommandBarVisible);
                UpdateTitleBar();
            }

            if (e.PropertyName == nameof(MainViewModel.IsZenMode) && sender is MainViewModel vm)
                OnZenModeChanged(vm.IsZenMode);

            if (e.PropertyName == nameof(MainViewModel.IsPerformanceOverlayVisible) && sender is MainViewModel mvm)
            {
                // Avalonia's own live FPS overlay (real compositor frame timing, not a hand-rolled
                // counter) — RendererDiagnostics is a Window/TopLevel-level rendering API, so it's
                // set here in the View rather than plumbing a Window reference into the ViewModel.
                RendererDiagnostics.DebugOverlays = mvm.IsPerformanceOverlayVisible
                    ? global::Avalonia.Rendering.RendererDebugOverlays.Fps
                    : global::Avalonia.Rendering.RendererDebugOverlays.None;
            }
        }

        /// <summary>
        /// Theater Mode used to only hide ORBIT's own chrome (nav/top bar) within whatever size
        /// the window already was — the taskbar and native window border stayed visible even in
        /// "fullscreen visualizer" mode. This makes it cover the whole screen with zero chrome.
        ///
        /// Deliberately NOT WindowState.FullScreen: this window uses
        /// Mica (see ApplyGlass), and toggling real FullScreen on top of that
        /// reproduced a hard, silent process-terminating crash on this machine (no managed
        /// exception, no Windows Event Log entry — consistent with a native compositor/swapchain
        /// failure, not a .NET fault). Maximized + no system decorations gets the same visual
        /// result (borderless, edge-to-edge) via a window-state path this app already exercises
        /// safely on every launch that restores a maximized window.
        /// </summary>
        private void OnZenModeChanged(bool isZenMode)
        {
            if (isZenMode)
            {
                _preFullScreenWindowState = WindowState;
                _preFullScreenDecorations = SystemDecorations;
                SystemDecorations = SystemDecorations.None;
                WindowState = WindowState.Maximized;
            }
            else
            {
                WindowState = _preFullScreenWindowState;
                SystemDecorations = _preFullScreenDecorations;
            }
        }

        private void OnKeyDown(object? sender, global::Avalonia.Input.KeyEventArgs e)
        {
            // Never apply window-level media shortcuts while typing in text input controls.
            if (IsTypingIntoTextInput(e))
                return;

            if (DataContext is MainViewModel vm)
            {
                switch (e.Key)
                {
                    case global::Avalonia.Input.Key.MediaPlayPause:
                        if (vm.PlayerViewModel.TogglePlayPauseCommand.CanExecute(null))
                        {
                            vm.PlayerViewModel.TogglePlayPauseCommand.Execute(null);
                            e.Handled = true;
                        }
                        break;

                    case global::Avalonia.Input.Key.MediaNextTrack:
                        if (vm.PlayerViewModel.NextTrackCommand.CanExecute(null))
                        {
                            vm.PlayerViewModel.NextTrackCommand.Execute(null);
                            e.Handled = true;
                        }
                        break;

                    case global::Avalonia.Input.Key.MediaPreviousTrack:
                        if (vm.PlayerViewModel.PreviousTrackCommand.CanExecute(null))
                        {
                            vm.PlayerViewModel.PreviousTrackCommand.Execute(null);
                            e.Handled = true;
                        }
                        break;

                    case global::Avalonia.Input.Key.MediaStop:
                        if (vm.PlayerViewModel.StopCommand.CanExecute(null))
                        {
                            vm.PlayerViewModel.StopCommand.Execute(null);
                            e.Handled = true;
                        }
                        break;

                    case global::Avalonia.Input.Key.Escape:
                        if (vm.KeyboardOverlay.IsVisible)
                        {
                            vm.KeyboardOverlay.Hide();
                            e.Handled = true;
                        }
                        // Theater Mode is now real OS fullscreen (see OnZenModeChanged) — Escape
                        // is the expected way out on every platform, so it needs an explicit exit,
                        // not just whatever the window manager's own chrome would normally offer.
                        else if (vm.IsZenMode)
                        {
                            vm.PlayerViewModel.ToggleTheaterModeCommand.Execute(null);
                            e.Handled = true;
                        }
                        else if (vm.PlayerViewModel.IsExpandedPlayerOpen)
                        {
                            vm.PlayerViewModel.ToggleExpandedPlayerCommand.Execute(null);
                            e.Handled = true;
                        }
                        break;
                }
            }
        }

        private bool IsTypingIntoTextInput(KeyEventArgs e)
        {
            if (e.Source is TextBox || e.Source is AutoCompleteBox)
                return true;

            var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
            return focused is TextBox || focused is AutoCompleteBox;
        }

        private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == ActualTransparencyLevelProperty)
                UpdateShellBase();

            if (e.Property == IsExtendedIntoWindowDecorationsProperty || e.Property == OffScreenMarginProperty || e.Property == WindowStateProperty)
                UpdateTitleBar();

            // Listen for Bounds changes to detect window resize
            if (e.Property == BoundsProperty && DataContext is MainViewModel vm)
            {
                var width = Bounds.Width;
                vm.WindowWidth = width; // the context panel's max width follows the window

                // Auto-collapse navigation below 800px
                if (width < 800 && !vm.IsNavigationCollapsed)
                    vm.IsNavigationCollapsed = true;
                else if (width >= 1200 && vm.IsNavigationCollapsed)
                    vm.IsNavigationCollapsed = false;

                // Responsive breakpoints for Epic 12 #111 / #112
                vm.IsMobileMode  = width < 600;

                var responsiveDisplayMode = MainViewModel.ResolveSidebarDisplayMode(width);
                if (this.FindControl<SplitView>("ShellSplitView") is { } shellSplitView && shellSplitView.DisplayMode != responsiveDisplayMode)
                {
                    shellSplitView.DisplayMode = responsiveDisplayMode;
                }
            }
        }

        private bool _placementRestored;

        private void OnWindowOpened(object? sender, EventArgs e)
        {
            // Try to get config from app services
            if (App.Current is App app && app.Services != null)
            {
                var config = app.Services.GetService(typeof(AppConfig)) as AppConfig;
                var configManager = app.Services.GetService(typeof(ConfigManager)) as ConfigManager;
                
                // Once: Opened also fires when the window comes back from the tray or the mini player, and then it
                // must keep the size and place it had.
                if (config != null && !_placementRestored)
                {
                    _placementRestored = true;
                    // Restore window state
                    if (!double.IsNaN(config.WindowWidth) && config.WindowWidth > 0)
                        Width = config.WindowWidth;
                    
                    if (!double.IsNaN(config.WindowHeight) && config.WindowHeight > 0)
                        Height = config.WindowHeight;
                    
                    if (!double.IsNaN(config.WindowX) && !double.IsNaN(config.WindowY)
                        && config.WindowX > -10000 && config.WindowY > -10000)
                    {
                        var candidatePos = new PixelPoint((int)config.WindowX, (int)config.WindowY);
                        var candidateRect = new PixelRect(
                            candidatePos,
                            new PixelSize(Math.Max(360, (int)Width), Math.Max(500, (int)Height)));
                        bool fitsAnyScreen = false;
                        foreach (var screen in Screens.All)
                        {
                            if (screen.WorkingArea.Intersects(candidateRect))
                            {
                                fitsAnyScreen = true;
                                break;
                            }
                        }
                        if (fitsAnyScreen)
                            Position = candidatePos;
                    }
                    
                    if (config.WindowMaximized)
                    {
                        WindowState = WindowState.Maximized;
                    }
                }
            }
            // Register Windows global hardware media keys (#694) so Play/Pause/Next/Prev work even when minimized.
            _globalMediaKeyHook?.Dispose();
            _globalMediaKeyHook = SLSKDONET.Services.Platform.WindowsGlobalMediaKeyHook.TryAttach(
                this,
                onPlayPause: () => DispatchMediaCommand(vm => vm.PlayerViewModel.TogglePlayPauseCommand),
                onNext: () => DispatchMediaCommand(vm => vm.PlayerViewModel.NextTrackCommand),
                onPrevious: () => DispatchMediaCommand(vm => vm.PlayerViewModel.PreviousTrackCommand),
                onStop: () => DispatchMediaCommand(vm => vm.PlayerViewModel.StopCommand));
            _mergedTitleBar?.Dispose();
            _mergedTitleBar = MergedTitleBar.TryAttach(this, this.FindControl<Border>("ShellTopBar"),
                this.FindControl<StackPanel>("CaptionButtons"), this.FindControl<Button>("MaximizeButton"));
            if (_globalMediaKeyHook is { UnavailableKeys: { Count: > 0 } keys })
            {
                var notifications = (App.Current as App)?.Services?.GetService(typeof(INotificationService)) as INotificationService;
                notifications?.Show("Media keys in use",
                    $"Another app is using: {string.Join(", ", keys)}. Close that app and switch back to ORBIT to use them here.",
                    NotificationType.Information);
            }
        }

        private void DispatchMediaCommand(Func<MainViewModel, System.Windows.Input.ICommand> selector)
        {
            if (DataContext is MainViewModel vm)
            {
                var cmd = selector(vm);
                if (cmd.CanExecute(null))
                    cmd.Execute(null);
            }
        }

        private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            // Closing the window (X button, Alt+F4, taskbar close) hides to the tray instead of
            // exiting, so the download engine keeps running unattended in the background — only
            // the tray's "Quit ORBIT" shuts the app down. Settings → Advanced → "Close button
            // minimises to tray" turns this off, and it is never done without a working tray
            // icon (the window would be unreachable).
            if (App.Current is App exitCheckApp && !exitCheckApp.IsExitRequested)
            {
                var tray = exitCheckApp.Services?.GetService(typeof(SLSKDONET.Services.Shell.TrayIconController))
                    as SLSKDONET.Services.Shell.TrayIconController;

                if (tray is { ShouldHideOnClose: true })
                {
                    e.Cancel = true;
                    Hide();

                    if (tray.TryClaimCloseHint())
                    {
                        try
                        {
                            if (exitCheckApp.Services?.GetService(typeof(SLSKDONET.Services.WindowsToastService))
                                is SLSKDONET.Services.WindowsToastService toastService)
                            {
                                toastService.ShowIfUnfocused(
                                    "ORBIT is still running",
                                    "Downloads continue in the background. Click the tray icon to reopen ORBIT, or right-click it to quit. Change this in Settings, Advanced.");
                            }
                        }
                        catch (Exception toastEx)
                        {
                            // Courtesy hint only; never worth failing the close over.
                            Serilog.Log.Debug(toastEx, "Close-to-tray hint toast failed");
                        }
                    }

                    return;
                }

                // Real quit (setting off, or no tray icon this session).
                exitCheckApp.IsExitRequested = true;
            }

            // Save window state
            if (App.Current is App app && app.Services != null)
            {
                var config = app.Services.GetService(typeof(AppConfig)) as AppConfig;
                var configManager = app.Services.GetService(typeof(ConfigManager)) as ConfigManager;
                
                if (config != null && configManager != null)
                {
                    if (WindowState == WindowState.Normal && IsVisible && Position.X > -10000 && Position.Y > -10000)
                    {
                        config.WindowWidth = Width;
                        config.WindowHeight = Height;
                        config.WindowX = Position.X;
                        config.WindowY = Position.Y;
                    }
                    config.WindowMaximized = WindowState == WindowState.Maximized;

                    configManager.Save(config);
                }
            }
        }
    }
}
