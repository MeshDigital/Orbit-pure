using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using SLSKDONET.Configuration;
using SLSKDONET.Services;
using SLSKDONET.Views; // For AsyncRelayCommand and RelayCommand

using SLSKDONET.Models;

namespace SLSKDONET.ViewModels;

public class ConnectionViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly ILogger<ConnectionViewModel> _logger;
    private readonly AppConfig _config;
    private readonly ConfigManager _configManager;
    private readonly ISoulseekAdapter _soulseek;
    private readonly ISoulseekCredentialService _credentialService;
    private readonly SpotifyAuthService _spotifyAuthService;
    private readonly IConnectionLifecycleService _lifecycle;
    private IDisposable? _lifecycleChangedSubscription;
    private EventHandler<bool>? _spotifyAuthHandler;
    private string? _pendingSavePassword;

    // Connection State
    private string _username = "";
    public string Username
    {
        get => _username;
        set => SetProperty(ref _username, value);
    }

    private bool _isConnected;
    public bool IsConnected
    {
        get => _isConnected;
        set
        {
            if (SetProperty(ref _isConnected, value)) OnPropertyChanged(nameof(HasSignInProblem));
        }
    }

    /// <summary>The status is something to act on (wrong password, no answer), not just "Disconnected" or "Connecting...".</summary>
    public bool HasSignInProblem =>
        !IsConnected && !IsInitializing && StatusText.Length > 0 && StatusText != "Disconnected" && !StatusText.EndsWith("...", StringComparison.Ordinal);

    private string _signInHelp = string.Empty;
    /// <summary>What to do about a failed sign-in, in words (same as in the setup wizard); empty when there is nothing to add.</summary>
    public string SignInHelp { get => _signInHelp; private set => SetProperty(ref _signInHelp, value); }

    /// <summary>In the empty password field: Connect then uses the stored password, if there is one.</summary>
    public string PasswordHint => RememberPassword && HasSavedPassword ? "Leave empty to use the saved one" : string.Empty;

    private bool _hasSavedPassword;
    private bool HasSavedPassword
    {
        get => _hasSavedPassword;
        set { if (SetProperty(ref _hasSavedPassword, value)) OnPropertyChanged(nameof(PasswordHint)); }
    }

    private bool _isSpotifyConnected;
    public bool IsSpotifyConnected
    {
        get => _isSpotifyConnected;
        set
        {
            if (SetProperty(ref _isSpotifyConnected, value))
                OnPropertyChanged(nameof(SpotifyStatusTooltip));
        }
    }

    /// <summary>Top-bar dot tooltips that say the state, not only what the dot is (#871).</summary>
    public string SoulseekStatusTooltip => $"Soulseek: {StatusText}. Click to manage the connection.";

    public string SpotifyStatusTooltip => IsSpotifyConnected
        ? "Spotify: connected."
        : "Spotify: not connected. Set it up in Settings, Connection.";

    /// <summary>"Others can reach you", or empty while that isn't known.</summary>
    public string ReachText => _soulseek.Reachability?.ShortText ?? "";

    private void OnReachabilityChanged() => Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(ReachText)));

    private string _statusText = "Disconnected";
    public string StatusText
    {
        get => _statusText;
        set
        {
            if (!SetProperty(ref _statusText, value)) return;
            SignInHelp = string.Empty; // belonged to the previous status
            OnPropertyChanged(nameof(SoulseekStatusTooltip));
            OnPropertyChanged(nameof(HasSignInProblem));
        }
    }

    private bool _isInitializing = false; // Used for "Connecting..." spinner on button
    public bool IsInitializing
    {
        get => _isInitializing;
        set
        {
            if (SetProperty(ref _isInitializing, value)) OnPropertyChanged(nameof(HasSignInProblem));
        }
    }

    // Reconnect state is now owned by ConnectionLifecycleService.
    // These local flags exist only for UI suppression (overlay / status text).

    // Login Overlay State
    private bool _isLoginOverlayVisible;
    public bool IsLoginOverlayVisible
    {
        get => _isLoginOverlayVisible;
        set => SetProperty(ref _isLoginOverlayVisible, value);
    }

    private bool _rememberPassword;
    public bool RememberPassword
    {
        get => _rememberPassword;
        set { if (SetProperty(ref _rememberPassword, value)) OnPropertyChanged(nameof(PasswordHint)); }
    }

    private bool _autoConnectEnabled;
    public bool AutoConnectEnabled
    {
        get => _autoConnectEnabled;
        set
        {
            if (SetProperty(ref _autoConnectEnabled, value))
                _lifecycle.AutoReconnectEnabled = value;
        }
    }

    // Commands
    public ICommand LoginCommand { get; }
    public ICommand ShowLoginCommand { get; }
    public ICommand DismissLoginCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand OpenAccountHelpCommand { get; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ConnectionViewModel(
        ILogger<ConnectionViewModel> logger,
        AppConfig config,
        ConfigManager configManager,
        ISoulseekAdapter soulseek,
        ISoulseekCredentialService credentialService,
        SpotifyAuthService spotifyAuthService,
        IEventBus eventBus,
        IConnectionLifecycleService lifecycle)
    {
        _logger = logger;
        _config = config;
        _configManager = configManager;
        _soulseek = soulseek;
        _credentialService = credentialService;
        _spotifyAuthService = spotifyAuthService;
        _lifecycle = lifecycle;

        // Initialize state from config
        Username = _config.Username ?? "";
        RememberPassword = _config.RememberPassword;
        AutoConnectEnabled = _config.AutoConnectEnabled;
        // Sync auto-reconnect policy with the lifecycle service
        _lifecycle.AutoReconnectEnabled = AutoConnectEnabled;
        
        // Show login overlay if not auto-connecting or if credentials missing
        IsLoginOverlayVisible = !_config.AutoConnectEnabled || string.IsNullOrEmpty(_config.Username);

        LoginCommand = new AsyncRelayCommand<string>(LoginAsync);
        ShowLoginCommand = new RelayCommand(ShowLogin);
        DismissLoginCommand = new RelayCommand(DismissLogin);
        DisconnectCommand = new RelayCommand(Disconnect);
        OpenAccountHelpCommand = new RelayCommand(OpenAccountHelpUrl);

        // Subscribe to lifecycle state changes — lifecycle service owns reconnect loop and state machine
        _lifecycleChangedSubscription = eventBus.GetEvent<ConnectionLifecycleStateChangedEvent>().Subscribe(evt =>
        {
            try
            {
                HandleLifecycleChange(evt);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to handle lifecycle state change event: {State}", evt.Current);
            }
        });

        // Initialize Auto-Connect
        if (AutoConnectEnabled)
        {
             // We use Post to ensure this happens after constructor finishes
             Dispatcher.UIThread.Post(async () => await AttemptAutoConnect());
        }
        else if (RememberPassword)
        {
             Dispatcher.UIThread.Post(async () => await LoadUsernameOnly());
        }

        if (_soulseek.Reachability is { } reachability) reachability.Changed += OnReachabilityChanged;

        // Subscribe to Spotify auth changes
        _spotifyAuthHandler = (s, isAuthenticated) => 
        {
            Dispatcher.UIThread.Post(() => IsSpotifyConnected = isAuthenticated);
        };
        _spotifyAuthService.AuthenticationChanged += _spotifyAuthHandler;
        
        // Initialize Spotify status (use Post to avoid blocking constructor)
        Dispatcher.UIThread.Post(() => IsSpotifyConnected = _spotifyAuthService.IsAuthenticated);
    }

    private async Task AttemptAutoConnect()
    {
        var creds = await _credentialService.LoadCredentialsAsync();
        HasSavedPassword = !string.IsNullOrEmpty(creds.Password);
        if (!string.IsNullOrEmpty(creds.Password))
        {
            if (!string.IsNullOrEmpty(creds.Username))
                Username = creds.Username;

            await LoginAsync(creds.Password);
        }
        else
        {
            IsLoginOverlayVisible = true;
        }
    }

    private async Task LoadUsernameOnly()
    {
        var creds = await _credentialService.LoadCredentialsAsync();
        HasSavedPassword = !string.IsNullOrEmpty(creds.Password);
        if (!string.IsNullOrEmpty(creds.Username))
            Username = creds.Username;
    }

    public async Task LoginAsync(string? password)
    {
        if (string.IsNullOrWhiteSpace(Username))
        {
            StatusText = "Please enter a username";
            return;
        }

        // If password provided in UI, use it. Otherwise try to use stored password if remembering is enabled.
        string? passwordToUse = password;

        if (string.IsNullOrEmpty(passwordToUse) && RememberPassword)
        {
             var creds = await _credentialService.LoadCredentialsAsync();
             if (!string.IsNullOrEmpty(creds.Password))
             {
                 passwordToUse = creds.Password;
             }
        }

        if (string.IsNullOrEmpty(passwordToUse))
        {
             StatusText = "Please enter a password";
             return;
        }

        IsInitializing = true;
        StatusText = "Connecting...";

        try
        {
            // Update config
            _config.Username = Username;
            _config.RememberPassword = RememberPassword;
            _config.AutoConnectEnabled = AutoConnectEnabled;
            _configManager.Save(_config);
            _pendingSavePassword = passwordToUse;

            await _lifecycle.RequestConnectAsync(passwordToUse);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Login failed");
            _pendingSavePassword = null;
            Dispatcher.UIThread.Post(() => StatusText = $"Login error: {ex.Message}");
        }
        finally
        {
            Dispatcher.UIThread.Post(() => IsInitializing = false);
        }
    }

    /// <summary>
    /// Re-reads the account from AppConfig after the setup wizard saved it, and hides the login
    /// dialog (the wizard already offered sign-in; the status dot reopens it).
    /// </summary>
    public void ReloadFromConfig()
    {
        Username = _config.Username ?? "";
        RememberPassword = _config.RememberPassword;
        AutoConnectEnabled = _config.AutoConnectEnabled;
        IsLoginOverlayVisible = false;
        if (IsConnected) StatusText = $"Connected as {Username}";
    }

    private void ShowLogin()
    {
        IsLoginOverlayVisible = true;
    }

    private void DismissLogin()
    {
        IsLoginOverlayVisible = false;
    }

    private void OpenAccountHelpUrl()
    {
        const string url = "https://www.slsknet.org/news/node/1";
        if (!SLSKDONET.Utils.ExternalUrlHelper.TryOpen(url))
            _logger.LogWarning("Failed to open Soulseek account help URL. Please visit {Url} manually.", url);
    }

    public void Disconnect()
    {
        _lifecycle.NotifyManualDisconnect();
        IsConnected = false;
        StatusText = "Disconnected";
        _ = _lifecycle.RequestDisconnectAsync("manual disconnect");
        // Do not force the login overlay here; transient reconnect cycles should
        // never look like credential loss.
    }

    public void Shutdown()
    {
        AutoConnectEnabled = false; // Prevent auto-reconnect
        _lifecycle.AutoReconnectEnabled = false;
        Disconnect();
    }

    private void HandleStateChange(string state)
    {
        Dispatcher.UIThread.Post(() =>
        {
            switch (state)
            {
                case "Connected":
                    IsConnected = true;
                    StatusText = $"Connected as {Username}";
                    IsLoginOverlayVisible = false;
                    break;
                case "Disconnected":
                    IsConnected = false;
                    StatusText = "Disconnected";
                    break;
                default:
                    StatusText = state;
                    break;
            }
        });
    }

    /// <summary>
    /// Translates <see cref="ConnectionLifecycleStateChangedEvent"/> from the lifecycle
    /// service into UI state (IsConnected, StatusText, IsInitializing).
    /// Auto-reconnect is fully owned by <see cref="IConnectionLifecycleService"/>.
    /// </summary>
    private void HandleLifecycleChange(ConnectionLifecycleStateChangedEvent evt)
    {
        Dispatcher.UIThread.Post(() =>
        {
            switch (evt.Current)
            {
                case "LoggedIn":
                    IsConnected = true;
                    IsInitializing = false;
                    StatusText = $"Connected as {Username}";
                    IsLoginOverlayVisible = false;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (RememberPassword)
                            {
                                if (!string.IsNullOrEmpty(_pendingSavePassword))
                                {
                                    await _credentialService.SaveCredentialsAsync(Username, _pendingSavePassword);
                                    Dispatcher.UIThread.Post(() => HasSavedPassword = true);
                                }
                            }
                            else
                            {
                                await _credentialService.DeleteCredentialsAsync();
                                Dispatcher.UIThread.Post(() => HasSavedPassword = false);
                            }
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to persist Soulseek credentials after LoggedIn transition");
                        }
                        finally
                        {
                            _pendingSavePassword = null;
                        }
                    });
                    break;

                case "Connecting":
                    IsConnected = false;
                    IsInitializing = true;
                    StatusText = "Connecting...";
                    break;

                case "LoggingIn":
                    IsInitializing = true;
                    StatusText = "Logging in...";
                    break;

                case "CoolingDown":
                    IsConnected = false;
                    IsInitializing = false;
                    StatusText = "Kicked by server (signed in elsewhere?) — reconnect manually when ready.";
                    break;

                case "Disconnecting":
                    IsInitializing = false;
                    StatusText = "Disconnecting...";
                    break;

                case "Disconnected":
                    IsConnected = false;
                    IsInitializing = false;
                    bool rejected = evt.Reason.StartsWith("login rejected:", StringComparison.OrdinalIgnoreCase);
                    if (rejected || evt.Reason.StartsWith("connect failed:", StringComparison.OrdinalIgnoreCase))
                    {
                        var result = Services.Setup.SoulseekLoginResultMapper.FromReason(evt.Reason);
                        StatusText = $"{(rejected ? "Sign-in" : "Connection")} failed: {result.Title}";
                        SignInHelp = result.Message;
                    }
                    else StatusText = "Disconnected";
                    if (evt.Reason.StartsWith("login rejected:", StringComparison.OrdinalIgnoreCase)
                     || !AutoConnectEnabled)
                        IsLoginOverlayVisible = true;
                    break;
            }
        });
    }

    private void StartAutoReconnectLoop()
    {
        // Auto-reconnect is now owned by ConnectionLifecycleService.
        // This stub is kept to avoid build errors from any remaining call sites
        // and will be removed in a follow-up cleanup.
    }

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    public void Dispose()
    {
        _lifecycleChangedSubscription?.Dispose();
        if (_soulseek.Reachability is { } reachability) reachability.Changed -= OnReachabilityChanged;
        if (_spotifyAuthHandler != null)
        {
            _spotifyAuthService.AuthenticationChanged -= _spotifyAuthHandler;
        }
    }
}
