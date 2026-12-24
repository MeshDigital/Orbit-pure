using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using SLSKDONET.Configuration;
using SLSKDONET.Models;
using SLSKDONET.Services.Input;
using SLSKDONET.ViewModels;
using SLSKDONET.Views.Avalonia;

namespace SLSKDONET.Services.Shell;

/// <summary>
/// Swaps the main window for the mini player and back (#810). Exactly one of them is on screen: opening the mini
/// player hides the main window, which also stops its drawing; whatever shows the main window again (closing
/// the mini player, the tray, a notification) closes the mini player. Playback is not involved: both windows
/// show the one <see cref="PlayerViewModel"/>.
/// </summary>
public sealed class MiniPlayerController : IDisposable
{
    private readonly TrayIconController _tray;
    private readonly IEventBus _events;
    private readonly IKeyboardMappingService _keys;
    private readonly AppConfig _config;
    private readonly ConfigManager _configManager;
    private readonly ILogger<MiniPlayerController> _logger;

    private Window? _main;
    private PlayerViewModel? _player;
    private MiniPlayerWindow? _mini;
    private IDisposable? _subscription;

    public MiniPlayerController(TrayIconController tray, IEventBus events, IKeyboardMappingService keys,
        AppConfig config, ConfigManager configManager, ILogger<MiniPlayerController> logger)
    {
        _tray = tray;
        _events = events;
        _keys = keys;
        _config = config;
        _configManager = configManager;
        _logger = logger;
    }

    /// <summary>The open mini player, or null.</summary>
    public MiniPlayerWindow? Window => _mini;

    /// <summary>UI thread, once the main window is shown.</summary>
    public void Start(Window main, PlayerViewModel player)
    {
        if (_main != null) return;
        (_main, _player) = (main, player);
        main.PropertyChanged += OnMainPropertyChanged;
        _tray.MiniPlayer = (Toggle, () => _mini != null);
        _subscription = _events.GetEvent<ToggleMiniPlayerEvent>().Subscribe(_ => Dispatcher.UIThread.Post(Toggle));
    }

    public void Toggle()
    {
        if (_mini != null) _mini.Close();
        else Open();
    }

    private void Open()
    {
        if (_main is not { } main || _player == null) return;
        try
        {
            PixelPoint? home = double.IsFinite(_config.MiniPlayerX) && double.IsFinite(_config.MiniPlayerY)
                ? new PixelPoint((int)_config.MiniPlayerX, (int)_config.MiniPlayerY) : null;
            var mini = new MiniPlayerWindow(_keys, home, _config.MiniPlayerShade) { DataContext = _player };
            if (home is { } spot) mini.Position = spot;
            mini.Closing += OnMiniClosing;
            mini.Show();
            _mini = mini; // only now: if it can't be shown, the main window stays
            main.Hide();
            mini.Activate();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[MiniPlayer] Could not open the mini player");
            _mini = null;
            ShowMain();
        }
    }

    private void OnMiniClosing(object? sender, WindowClosingEventArgs e)
    {
        if (sender is not MiniPlayerWindow mini) return;
        mini.Closing -= OnMiniClosing;
        _mini = null;
        Remember(mini);
        bool quitting = Application.Current is App { IsExitRequested: true }
            || e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown;
        // Before this window is gone: with no window open at all, Avalonia would end the app.
        if (!quitting) ShowMain();
    }

    private void Remember(MiniPlayerWindow mini)
    {
        try
        {
            if (mini.Home is { } home) (_config.MiniPlayerX, _config.MiniPlayerY) = (home.X, home.Y);
            _config.MiniPlayerShade = mini.IsShade;
            _configManager.Save(_config);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[MiniPlayer] Could not save the mini player's place");
        }
    }

    private void ShowMain()
    {
        _tray.ShowWindow(); // restores a minimised window and brings it to the front
        if (_main is { IsVisible: false } main) main.Show(); // the tray never started
    }

    private void OnMainPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.IsVisibleProperty && _main is { IsVisible: true }) _mini?.Close();
    }

    public void Dispose()
    {
        _subscription?.Dispose();
        if (_main != null) _main.PropertyChanged -= OnMainPropertyChanged;
        _tray.MiniPlayer = null;
    }
}
