using System;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging;
using SLSKDONET.Views;

namespace SLSKDONET.Services.Input;

/// <summary>
/// Single-rule global keyboard router attached to the main window:
///   text box first, then active page or focused control, then the window.
///
/// Global shortcuts run in the Bubble phase (only if unhandled by text inputs and
/// the active page). A tiny Tunnel helper prevents a mouse-clicked <see cref="Button"/>
/// (focused via pointer, without <c>:focus-visible</c>) from re-triggering on Space,
/// forwarding plain Space past the button to the active page or window instead.
/// </summary>
public sealed class KeyboardEventRouter : IDisposable
{
    private readonly IKeyboardMappingService      _mapping;
    private readonly Lazy<MainViewModel>          _mainVm;
    private readonly ILogger<KeyboardEventRouter> _logger;

    private TopLevel? _topLevel;
    private bool      _reRoutingSpace;
    private bool      _suppressNextSpaceKeyUp;
    private bool      _disposed;

    public KeyboardEventRouter(
        IKeyboardMappingService      mapping,
        Lazy<MainViewModel>          mainVm,
        ILogger<KeyboardEventRouter> logger)
    {
        _mapping = mapping;
        _mainVm  = mainVm;
        _logger  = logger;
    }

    // ─── Attachment ───────────────────────────────────────────────────────────

    /// <summary>
    /// Attach to <paramref name="topLevel"/> (main window). Calling this again with the SAME
    /// TopLevel is a no-op; calling it with a DIFFERENT one detaches from the old TopLevel
    /// first and re-attaches to the new one.
    /// </summary>
    public void Attach(TopLevel topLevel)
    {
        if (_topLevel == topLevel) return;

        Detach();

        _topLevel = topLevel;
        topLevel.AddHandler(InputElement.KeyDownEvent, OnKeyDownTunnel, RoutingStrategies.Tunnel);
        topLevel.AddHandler(InputElement.KeyUpEvent, OnKeyUpTunnel, RoutingStrategies.Tunnel);
        topLevel.AddHandler(InputElement.KeyDownEvent, OnKeyDownBubble, RoutingStrategies.Bubble);
        _logger.LogInformation("[KeyboardRouter] Attached to TopLevel");
    }

    private void Detach()
    {
        if (_topLevel == null) return;
        _topLevel.RemoveHandler(InputElement.KeyDownEvent, OnKeyDownTunnel);
        _topLevel.RemoveHandler(InputElement.KeyUpEvent, OnKeyUpTunnel);
        _topLevel.RemoveHandler(InputElement.KeyDownEvent, OnKeyDownBubble);
        _topLevel = null;
    }

    /// <summary>
    /// Process a key-down event directly (e.g. from <see cref="GlobalHotkeyService"/>).
    /// Returns true when the event was consumed.
    /// </summary>
    public bool HandleKeyDown(KeyEventArgs e)
    {
        OnKeyDownBubble(null, e);
        return e.Handled;
    }

    // ─── Tunnel: prevent mouse-clicked buttons from re-firing on Space ───────

    private void OnKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if (_reRoutingSpace) return;
        if (e.Key != Key.Space || e.KeyModifiers != KeyModifiers.None) return;
        if (IsTextInput(e)) return;

        var focusedControl = _topLevel?.FocusManager?.GetFocusedElement() as Control;
        var btn = (focusedControl as Button)
            ?? (e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true);
        if (btn == null) return;

        // Keyboard-focused (:focus-visible) buttons keep Space and leave the player alone.
        if (btn.Classes.Contains(":focus-visible"))
        {
            _suppressNextSpaceKeyUp = false;
            return;
        }

        // Pointer-focused button: suppress its click (including on KeyUp) and re-raise
        // Space above the button so the active page or window handles it normally.
        _suppressNextSpaceKeyUp = true;
        e.Handled = true;

        InputElement target = FindNonButtonAncestor(btn) ?? (InputElement?)_topLevel ?? btn;
        var forwarded = new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = Key.Space,
            KeyModifiers = KeyModifiers.None,
            PhysicalKey = e.PhysicalKey,
            KeySymbol = e.KeySymbol,
            Source = target,
        };

        try
        {
            _reRoutingSpace = true;
            target.RaiseEvent(forwarded);
        }
        finally
        {
            _reRoutingSpace = false;
        }
    }

    private void OnKeyUpTunnel(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || !_suppressNextSpaceKeyUp) return;
        _suppressNextSpaceKeyUp = false;
        e.Handled = true;
    }

    private static InputElement? FindNonButtonAncestor(Control btn)
    {
        for (var v = btn.GetVisualParent(); v != null; v = v.GetVisualParent())
        {
            if (v is InputElement ie && v is not Button)
                return ie;
        }
        return null;
    }

    // ─── Bubble: window shortcuts after text box and active page/control ─────

    private void OnKeyDownBubble(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        if (IsTextInput(e)) return;

        var binding = _mapping.ResolveBinding(e.Key, e.KeyModifiers, focusedDeck: 0);
        if (binding != null)
        {
            _logger.LogDebug("[KeyboardRouter] {Action}", binding.Action);
            e.Handled = DispatchAction(binding.Action);
            return;
        }

        // Convenience aliases that stay outside the configurable single-binding table.
        if (e.KeyModifiers == KeyModifiers.Control)
        {
            if (e.Key == Key.L)
                e.Handled = ExecICommand(_mainVm.Value.NavigateLibraryCommand);
            else if (e.Key == Key.D)
                e.Handled = ExecICommand(_mainVm.Value.NavigateProjectsCommand);
        }
        else if (e.Key == Key.S && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift))
        {
            e.Handled = ExecICommand(_mainVm.Value.NavigateSettingsCommand);
        }
    }

    private bool IsTextInput(KeyEventArgs e)
    {
        if (e.Source is Visual src &&
            (src.FindAncestorOfType<TextBox>(includeSelf: true) != null ||
             src.FindAncestorOfType<AutoCompleteBox>(includeSelf: true) != null))
            return true;

        var focused = _topLevel?.FocusManager?.GetFocusedElement();
        if (focused is TextBox or AutoCompleteBox)
            return true;

        return focused is Visual fv &&
            (fv.FindAncestorOfType<TextBox>(includeSelf: true) != null ||
             fv.FindAncestorOfType<AutoCompleteBox>(includeSelf: true) != null);
    }

    // ─── Action dispatch ──────────────────────────────────────────────────────

    private bool DispatchAction(KeyboardAction action)
    {
        var main = _mainVm.Value;

        switch (action)
        {
            // ── Playback ─────────────────────────────────────────────────────
            case KeyboardAction.PlayPause:
                return ExecICommand(main.PlayerViewModel.TogglePlayPauseCommand);

            case KeyboardAction.SeekBackward:
                return ExecICommand(main.PlayerViewModel.SeekBackwardCommand);

            case KeyboardAction.SeekForward:
                return ExecICommand(main.PlayerViewModel.SeekForwardCommand);

            // ── Search ───────────────────────────────────────────────────────
            case KeyboardAction.SearchFocus:
                return ExecICommand(main.FocusSearchCommand);

            case KeyboardAction.OpenCommandSearch:
                return ExecICommand(main.OpenCommandSearchCommand);

            // ── Global navigation ────────────────────────────────────────────
            case KeyboardAction.NavigateHome:
                return ExecICommand(main.NavigateHomeCommand);

            case KeyboardAction.NavigateSearch:
                return ExecICommand(main.NavigateSearchCommand);

            case KeyboardAction.NavigateLibrary:
                return ExecICommand(main.NavigateLibraryCommand);

            case KeyboardAction.NavigateDownloads:
                return ExecICommand(main.NavigateProjectsCommand);

            case KeyboardAction.NavigateSettings:
            case KeyboardAction.OpenSettings:
                return ExecICommand(main.NavigateSettingsCommand);

            case KeyboardAction.NavigateBack:
                return ExecICommand(main.GoBackCommand);

            case KeyboardAction.NavigateForward:
                return ExecICommand(main.GoForwardCommand);

            // ── Window & overlay ─────────────────────────────────────────────
            case KeyboardAction.TogglePlayer:
                return ExecICommand(main.TogglePlayerCommand);

            case KeyboardAction.ToggleMiniPlayer:
                return ExecICommand(main.PlayerViewModel.ToggleMiniPlayerCommand);

            case KeyboardAction.ToggleNavigation:
                return ExecICommand(main.ToggleNavigationCommand);

            case KeyboardAction.ToggleTheaterMode:
                return ExecICommand(main.ToggleZenModeCommand);

            case KeyboardAction.ToggleTopBar:
                return ExecICommand(main.ToggleTopBarCommand);

            case KeyboardAction.TogglePerformanceOverlay:
                return ExecICommand(main.TogglePerformanceOverlayCommand);

            case KeyboardAction.SendFeedback:
                return ExecICommand(main.SendFeedbackCommand);

            case KeyboardAction.ShowKeyboardOverlay:
                main.ToggleKeyboardOverlay(_mapping);
                return true;

            default:
                return false;
        }
    }

    // ─── Dispatch helpers ─────────────────────────────────────────────────────

    /// Execute an ICommand (MainViewModel / PlayerViewModel commands).
    private static bool ExecICommand(ICommand? cmd, object? param = null)
    {
        if (cmd == null || !cmd.CanExecute(param)) return false;
        cmd.Execute(param);
        return true;
    }

    // ─── IDisposable ──────────────────────────────────────────────────────────

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Detach();
    }
}
