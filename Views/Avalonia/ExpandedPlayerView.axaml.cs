using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia;

/// <summary>
/// Fullscreen player. Code-behind handles what bindings can't: sizing the cover and lyrics, keyboard
/// control, keeping the queue scrolled to the playing track, and fading the controls out while the mouse is idle.
/// </summary>
public partial class ExpandedPlayerView : UserControl
{
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(3.5);

    /// <summary>A pointer "move" smaller than this is not the user moving the mouse.</summary>
    private const double PointerMoveEpsilon = 1.0;

    private const double NarrowStage = 720, MaxLyricsWidth = 760, TextUnderCover = 152;

    private readonly ListBox? _queueList;
    private readonly Grid? _mainColumn;
    private readonly StackPanel? _nowPlayingHeader;
    private readonly Panel?[] _fadeables;
    private readonly DispatcherTimer _idleTimer;
    private PlayerViewModel? _vm;

    // Idle detection needs to tell a real mouse move from a synthetic one. Avalonia re-hit-tests and
    // re-raises PointerMoved when the element under a *stationary* cursor changes (the seek thumb
    // slides with every position tick; the queue list scrolls on track change). Waking the chrome on
    // those made it unhide itself a couple of seconds after fading out, fade again, unhide again —
    // the "UI keeps coming back on its own" loop. Only genuine movement counts here.
    private Point _lastPointerPosition;
    private bool _hasPointerPosition;

    private static readonly Cursor HiddenCursor = new(StandardCursorType.None);
    private static readonly Cursor VisibleCursor = Cursor.Default;

    public ExpandedPlayerView()
    {
        InitializeComponent();
        _queueList = this.FindControl<ListBox>("QueueList");
        _mainColumn = this.FindControl<Grid>("MainColumn");
        _nowPlayingHeader = this.FindControl<StackPanel>("NowPlayingHeader");
        _fadeables = new[] { this.FindControl<Panel>("Chrome"), this.FindControl<Panel>("Transport"), this.FindControl<Panel>("QueueColumn") };

        if (_mainColumn != null)
            _mainColumn.SizeChanged += (_, e) => UpdateNowPlayingHeaderPlacement(e.NewSize.Width);
        Stage.SizeChanged += (_, _) => FitStage();
        LyricsStage.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) FitStage(); };

        _idleTimer = new DispatcherTimer { Interval = IdleDelay };
        _idleTimer.Tick += (_, _) =>
        {
            _idleTimer.Stop();
            // Never fade while paused: a paused player with no controls on screen has no discoverable
            // way back (the user has to move the mouse to find out there is anything there at all).
            if (_vm?.IsPlaying == true) SetIdle(true);
        };

        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, (_, _) => WakeChrome(), RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    /// <summary>
    /// Only a pointer that actually travelled wakes the chrome. Compares against the previous
    /// position instead of trusting every PointerMoved: see <see cref="_lastPointerPosition"/>.
    /// </summary>
    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        var position = e.GetPosition(this);

        if (_hasPointerPosition &&
            Math.Abs(position.X - _lastPointerPosition.X) < PointerMoveEpsilon &&
            Math.Abs(position.Y - _lastPointerPosition.Y) < PointerMoveEpsilon)
        {
            return;
        }

        _lastPointerPosition = position;
        _hasPointerPosition = true;
        WakeChrome();
    }

    private void UpdateNowPlayingHeaderPlacement(double mainColumnWidth)
    {
        if (_nowPlayingHeader == null || mainColumnWidth <= 0) return;
        bool dropRow = mainColumnWidth < 960;
        Grid.SetRow(_nowPlayingHeader, dropRow ? 1 : 0);
        _nowPlayingHeader.Margin = dropRow ? new Thickness(0, 8, 0, 0) : default;

        // Narrow (a small window with the queue open): the side buttons go under the play buttons instead of into them.
        bool narrow = mainColumnWidth < 920;
        Grid.SetRow(PlayOptions, narrow ? 1 : 0);
        Grid.SetRow(VolumeControls, narrow ? 1 : 0);
        Grid.SetColumnSpan(PlayOptions, narrow ? 2 : 1);
        VisualName.MinWidth = VisualName.MaxWidth = narrow ? 64 : 112;
    }

    /// <summary>The cover grows with the window. Lyrics get over half the width; in a narrow window all of it.</summary>
    private void FitStage()
    {
        double width = Stage.Bounds.Width, height = Stage.Bounds.Height;
        if (width <= 0 || height <= 0) return;
        bool lyrics = LyricsStage.IsVisible, narrow = lyrics && width < NarrowStage;
        Cover.IsVisible = !narrow;
        // Shares of the width, never a fixed one: that would hold the player open when the window gets smaller.
        double words = !lyrics ? 0 : narrow ? 1 : Math.Min(0.56, MaxLyricsWidth / width);
        Stage.ColumnDefinitions[0].Width = new GridLength(1 - words, GridUnitType.Star);
        Stage.ColumnDefinitions[1].Width = new GridLength(words, GridUnitType.Star);
        double free = Math.Min(height - TextUnderCover, width * (1 - words) - 48);
        Artwork.Width = Artwork.Height = Math.Clamp(free, 96, 480);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm != null) _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm = DataContext as PlayerViewModel;
        if (_vm != null)
        {
            _vm.PropertyChanged += OnVmPropertyChanged;
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PlayerViewModel.IsExpandedPlayerOpen) when _vm?.IsExpandedPlayerOpen == true:
                // Take keyboard focus and show the controls whenever the player opens.
                Dispatcher.UIThread.Post(() =>
                {
                    Focus();
                    WakeChrome();
                    ScrollQueueToCurrent();
                }, DispatcherPriority.Background);
                break;
            case nameof(PlayerViewModel.CurrentQueueIndex):
                Dispatcher.UIThread.Post(ScrollQueueToCurrent, DispatcherPriority.Background);
                break;
            case nameof(PlayerViewModel.IsPlaying) when _vm?.IsPlaying == false:
                WakeChrome(); // paused: keep the controls visible
                break;
        }
    }

    private void ScrollQueueToCurrent()
    {
        if (_vm == null || _queueList == null || !_queueList.IsEffectivelyVisible) return;
        var index = _vm.CurrentQueueIndex;
        if (index >= 0 && index < _vm.Queue.Count)
            _queueList.ScrollIntoView(index);
    }

    private void WakeChrome()
    {
        SetIdle(false);
        _idleTimer.Stop();
        if (_vm?.IsExpandedPlayerOpen == true) _idleTimer.Start();
    }

    private void SetIdle(bool idle)
    {
        foreach (var panel in _fadeables)
        {
            if (panel is null) continue;
            if (panel.Classes.Contains("idle") == idle) continue; // idempotent: no spurious re-transitions
            panel.Classes.Set("idle", idle);
        }

        var cursor = idle ? HiddenCursor : VisibleCursor;
        if (!Equals(Cursor, cursor)) Cursor = cursor;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm == null || !_vm.IsExpandedPlayerOpen) return;
        // Let text boxes (none today) keep their keys.
        if (e.Source is TextBox) return;

        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        switch (e.Key)
        {
            case Key.Escape:
                Execute(_vm.ToggleExpandedPlayerCommand);
                break;
            case Key.Space:
                var focusedBtn = (TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Button)
                    ?? (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true);
                if (focusedBtn != null && focusedBtn.Classes.Contains(":focus-visible")) return;
                Execute(_vm.TogglePlayPauseCommand);
                break;
            case Key.Left:
                Execute(shift ? _vm.PreviousTrackCommand : _vm.SeekBackwardCommand);
                break;
            case Key.Right:
                Execute(shift ? _vm.NextTrackCommand : _vm.SeekForwardCommand);
                break;
            case Key.Up:
                _vm.Volume = Math.Min(100, _vm.Volume + 5);
                break;
            case Key.Down:
                _vm.Volume = Math.Max(0, _vm.Volume - 5);
                break;
            case Key.M:
                Execute(_vm.ToggleMuteCommand);
                break;
            case Key.Q:
                Execute(_vm.ToggleExpandedQueueCommand);
                break;
            case Key.L:
                Execute(_vm.ToggleLyricsCommand);
                break;
            case Key.F:
                Execute(_vm.ToggleTheaterModeCommand);
                break;
            case Key.V:
                if (shift) _vm.PreviousVisualizerPresetCommand.Execute().Subscribe();
                else _vm.CycleVisualizerPresetCommand.Execute().Subscribe();
                break;
            default:
                return;
        }
        WakeChrome();
        e.Handled = true;
    }

    private static void Execute(System.Windows.Input.ICommand? command)
    {
        if (command?.CanExecute(null) == true) command.Execute(null);
    }
}
