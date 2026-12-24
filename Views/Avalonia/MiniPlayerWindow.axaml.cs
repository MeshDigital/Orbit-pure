using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using SLSKDONET.Services.Input;
using SLSKDONET.Services.Shell;
using SLSKDONET.ViewModels;

namespace SLSKDONET.Views.Avalonia;

/// <summary>
/// The mini player's window: dragging, its two sizes, its place on screen and its keys. Closing it, in any way,
/// means "back to the full window"; <see cref="MiniPlayerController"/> does that part.
/// </summary>
public partial class MiniPlayerWindow : Window
{
    private readonly IKeyboardMappingService? _keys;
    private PixelPoint? _home;    // where the user wants it; it moves off this spot only to stay on screen
    private PixelPoint? _placed;  // the last position set from here, so a drag can be told apart
    private bool _swallowSpaceUp;
    private bool _opened;         // before that, the system picks a position of its own

    public MiniPlayerWindow() : this(null, null, false) { }

    public MiniPlayerWindow(IKeyboardMappingService? keys, PixelPoint? home, bool shade)
    {
        _keys = keys;
        _home = home;
        InitializeComponent();
        IsShade = shade;

        AddHandler(KeyDownEvent, OnKeyTunnel, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnKeyUpTunnel, RoutingStrategies.Tunnel);
        PositionChanged += (_, e) => { if (_opened && e.Point != _placed) _home = e.Point; };
        SizeChanged += (_, _) => KeepOnScreen();
        Opened += (_, _) =>
        {
            _opened = true;
            KeepOnScreen();
            (IsShade ? ShadePlayButton : PlayButton).Focus();
        };
    }

    /// <summary>One line instead of the compact player.</summary>
    public bool IsShade
    {
        get => ShadeView.IsVisible;
        set => (ShadeView.IsVisible, CompactView.IsVisible) = (value, !value);
    }

    /// <summary>The spot to remember; null when it never got a place.</summary>
    public PixelPoint? Home => _home;

    /// <summary>Growing for a mix must not push it under the taskbar; afterwards it goes back to its own spot.</summary>
    private void KeepOnScreen()
    {
        if (!_opened || Bounds.Width <= 0 || Screens.All.Count == 0) return;
        var areas = Screens.All.Select(s => s.WorkingArea).ToList();
        var primary = (Screens.Primary ?? Screens.All[0]).WorkingArea;
        var spot = MiniPlayerPlacement.Resolve(_home, PixelSize.FromSize(Bounds.Size, DesktopScaling), areas, primary);
        _placed = spot;
        _home ??= spot;
        if (Position != spot) Position = spot;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        // Buttons, sliders and the waveform handle their own presses; anything else is the "title bar".
        if (e.Handled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2) Close();
        else BeginMoveDrag(e);
    }

    private void OnShadeClick(object? sender, RoutedEventArgs e)
    {
        IsShade = !IsShade;
        (IsShade ? ShadePlayButton : PlayButton).Focus();
    }

    private void OnFullWindowClick(object? sender, RoutedEventArgs e) => Close();

    /// <summary>As in the main window: Space plays or pauses, also right after a button was clicked with the mouse.
    /// A button reached with Tab keeps its Space.</summary>
    private void OnKeyTunnel(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || e.KeyModifiers != KeyModifiers.None) return;
        if ((e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not { } button || button.Classes.Contains(":focus-visible")) return;
        _swallowSpaceUp = e.Handled = Run(KeyboardAction.PlayPause);
    }

    private void OnKeyUpTunnel(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || !_swallowSpaceUp) return;
        _swallowSpaceUp = false;
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
        else if (_keys?.ResolveBinding(e.Key, e.KeyModifiers, focusedDeck: 0) is { } binding)
        {
            e.Handled = Run(binding.Action);
        }
    }

    /// <summary>The shortcuts that make sense without the main window, on the user's own keys.</summary>
    private bool Run(KeyboardAction action)
    {
        if (DataContext is not PlayerViewModel player) return false;
        var command = action switch
        {
            KeyboardAction.PlayPause => player.TogglePlayPauseCommand,
            KeyboardAction.SeekBackward => player.SeekBackwardCommand,
            KeyboardAction.SeekForward => player.SeekForwardCommand,
            KeyboardAction.ToggleMiniPlayer => player.ToggleMiniPlayerCommand,
            _ => null,
        };
        if (command?.CanExecute(null) != true) return false;
        command.Execute(null);
        return true;
    }
}
