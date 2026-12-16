using System;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging;
using SLSKDONET.ViewModels;
using SLSKDONET.Views;
using SLSKDONET.Views.Avalonia;

namespace SLSKDONET.Services.Input;

/// <summary>
/// Subscribes to the main window's key-down tunnel, maps events via
/// <see cref="IKeyboardMappingService"/>, and dispatches only actions that have
/// a live target in the shell (main player play/pause, focus search, page
/// navigation, and the keyboard-shortcut overlay). All other keys are left
/// unhandled so the active page receives them.
///
/// Text inputs (TextBox, AutoCompleteBox) suppress routing so keyboard
/// typing is never interrupted.
/// </summary>
public sealed class KeyboardEventRouter : IDisposable
{
    private readonly IKeyboardMappingService      _mapping;
    private readonly Lazy<MainViewModel>          _mainVm;
    private readonly ILogger<KeyboardEventRouter> _logger;

    private TopLevel? _topLevel;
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
    /// Attach to <paramref name="topLevel"/> (main window) using a tunnel handler. Calling this
    /// again with the SAME TopLevel is a no-op; calling it with a DIFFERENT one detaches from
    /// the old TopLevel first and re-attaches to the new one — this matters because
    /// GlobalHotkeyService's constructor runs while the app's splash screen is still
    /// desktop.MainWindow (see App.axaml.cs's startup sequence), so the first Attach call binds
    /// to a window that's about to close; GlobalHotkeyService.AttachToCurrentMainWindow() calls
    /// this again once the real MainWindow is showing, and needs it to actually take effect.
    /// </summary>
    public void Attach(TopLevel topLevel)
    {
        if (_topLevel == topLevel) return;

        if (_topLevel != null)
        {
            _topLevel.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
        }

        _topLevel = topLevel;
        topLevel.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        _logger.LogInformation("[KeyboardRouter] Attached to TopLevel");
    }

    /// <summary>
    /// Process a key-down event directly (e.g. from <see cref="GlobalHotkeyService"/>).
    /// Returns true when the event was consumed.
    /// </summary>
    public bool HandleKeyDown(KeyEventArgs e)
    {
        OnKeyDown(null, e);
        return e.Handled;
    }

    // ─── Core routing ─────────────────────────────────────────────────────────

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        // Suppress when a text control has focus or originated the event
        if (e.Source is TextBox or AutoCompleteBox
            || _topLevel?.FocusManager?.GetFocusedElement() is TextBox or AutoCompleteBox)
            return;

        var binding = _mapping.ResolveBinding(e.Key, e.KeyModifiers, focusedDeck: 0);
        if (binding == null) return;

        _logger.LogDebug("[KeyboardRouter] {Action}", binding.Action);
        e.Handled = DispatchAction(binding.Action, e);
    }

    // ─── Action dispatch ──────────────────────────────────────────────────────

    private bool DispatchAction(KeyboardAction action, KeyEventArgs e)
    {
        var main = _mainVm.Value;

        switch (action)
        {
            // ── Playback ─────────────────────────────────────────────────────
            case KeyboardAction.PlayPause:
                // When focus is inside Cue Forge with a track loaded, CueForgePage.OnSpaceTunnel
                // owns plain Space (stops cue prelisten first and toggles Cue Forge transport).
                if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None
                    && (e.Source as Visual)?.FindAncestorOfType<CueForgePage>(includeSelf: true)?.DataContext is CueForgeViewModel { HasTrackLoaded: true })
                {
                    return false;
                }
                return ExecICommand(main.PlayerViewModel.TogglePlayPauseCommand);

            // ── Search ───────────────────────────────────────────────────────
            case KeyboardAction.SearchFocus:
                return ExecICommand(main.FocusSearchCommand);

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

            // ── Overlay ───────────────────────────────────────────────────────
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
        if (_topLevel != null)
        {
            _topLevel.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
            _topLevel = null;
        }
    }
}
