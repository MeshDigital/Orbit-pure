using System;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using SLSKDONET.Configuration;
using SLSKDONET.Models;
using SLSKDONET.Views;
using Soulseek;

namespace SLSKDONET.Services;

/// <summary>
/// Phase B — deterministic connection lifecycle state machine.
///
/// Owns:
///   • The single authoritative <see cref="CurrentState"/> the rest of the
///     app should observe (via <see cref="ConnectionLifecycleStateChangedEvent"/>).
///   • The serialized command gate (one connect attempt at a time).
///   • The auto-reconnect loop with jitter, quick-retry cap, and
///     CoolingDown awareness.
///   • Kick-cooldown enforcement (60 s) before any reconnect is started.
///
/// Callers must use <see cref="RequestConnectAsync"/> /
/// <see cref="RequestDisconnectAsync"/> instead of calling
/// <see cref="ISoulseekAdapter"/> directly.
/// </summary>
public sealed class ConnectionLifecycleService : IConnectionLifecycleService, IDisposable
{
    // ── valid transition table ──────────────────────────────────────────
    private static readonly HashSet<(ConnectionLifecycleState, ConnectionLifecycleState)> ValidTransitions = new()
    {
        (ConnectionLifecycleState.Disconnected,  ConnectionLifecycleState.Connecting),
        (ConnectionLifecycleState.Connecting,    ConnectionLifecycleState.LoggingIn),
        (ConnectionLifecycleState.Connecting,    ConnectionLifecycleState.LoggedIn),   // fast path: state may already include LoggedIn
        (ConnectionLifecycleState.Connecting,    ConnectionLifecycleState.Disconnected),
        (ConnectionLifecycleState.Connecting,    ConnectionLifecycleState.CoolingDown),
        (ConnectionLifecycleState.LoggingIn,     ConnectionLifecycleState.LoggedIn),
        (ConnectionLifecycleState.LoggingIn,     ConnectionLifecycleState.Disconnected),
        (ConnectionLifecycleState.LoggingIn,     ConnectionLifecycleState.CoolingDown),
        (ConnectionLifecycleState.LoggedIn,      ConnectionLifecycleState.Disconnecting),
        (ConnectionLifecycleState.LoggedIn,      ConnectionLifecycleState.CoolingDown),
        (ConnectionLifecycleState.LoggedIn,      ConnectionLifecycleState.Disconnected),
        (ConnectionLifecycleState.Disconnecting, ConnectionLifecycleState.Disconnected),
        (ConnectionLifecycleState.CoolingDown,   ConnectionLifecycleState.Connecting),
        (ConnectionLifecycleState.CoolingDown,   ConnectionLifecycleState.Disconnected),
    };

    private const int MaxQuickRetries              = 1;
    private const int QuickRetryBaseMs             = 20_000; // 20 s for the single quick retry before exponential backoff
    private const int KickCooldownSeconds          = 60;
    private const double JitterFraction            = 0.20;   // ±20 % jitter on all delays
    // Server-side login throttle detection: if we get N consecutive LoggingIn drops
    // (UNKNOWN_UNPLANNED_DROP during handshake, not a session eviction), apply a
    // progressive cooldown so we stop hammering a server that is already rate-limiting us.
    private const int LoginThrottleDropThreshold   = 2;   // trigger after 2 consecutive mid-handshake drops
    private const int LoginThrottleCooldownSeconds = 120; // 2 min base cooldown
    private const int LoginThrottleMaxCooldownSecs = 600; // escalates up to 10 min

    // ── dependencies ────────────────────────────────────────────────────
    private readonly ILogger<ConnectionLifecycleService> _logger;
    private readonly ISoulseekAdapter _soulseek;
    private readonly IEventBus _eventBus;

    // ── subscriptions ────────────────────────────────────────────────────
    private readonly IDisposable _stateChangedSub;
    private readonly IDisposable _kickedSub;

    // ── state ────────────────────────────────────────────────────────────
    private ConnectionLifecycleState _state = ConnectionLifecycleState.Disconnected;
    private readonly SemaphoreSlim _commandLock = new(1, 1);
    private string? _lastPassword;
    private volatile bool _manualDisconnect;
    private volatile bool _kickedByServer;
    private int _reconnectRetryCount;
    private int _quickRetryCount;
    private DateTime _coolingUntilUtc = DateTime.MinValue;
    private int _reconnectLoopActive;
    private readonly Random _rng = new();
    private CancellationTokenSource? _activeConnectCts;
    private string? _lastDisconnectStatusReason;
    private bool _inLoginConflict; // set when UNKNOWN_UNPLANNED_DROP_LOGGED_IN detected

    // #329: real evictions (LOGGED_IN drops) are counted on their own. _reconnectRetryCount also counts plain connect
    // timeouts, which made three server timeouts read as "evicted 3× by a competing login". Evictions within
    // EvictionWindow of each other add up across logins, so a genuine login ping-pong still escalates.
    private static readonly TimeSpan EvictionWindow = TimeSpan.FromMinutes(30);
    internal const int EvictionEscalationThreshold = 3;
    private int _evictionCount;
    private DateTime _lastEvictionUtc = DateTime.MinValue;

    /// <summary>Real competing-login evictions in the current window (tests and diagnostics).</summary>
    internal int EvictionCount => _evictionCount;

    /// <summary>True while a competing-login cooldown governs reconnects (tests and diagnostics).</summary>
    internal bool InLoginConflict => _inLoginConflict;

    /// <summary>A connect that failed at the network level (timeout, refused, unreachable), not a login conflict.</summary>
    internal static bool IsNetworkFailure(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is System.Net.Sockets.SocketException or TimeoutException or System.IO.IOException) return true;
            if (e.GetType().Name is "ConnectionException" or "ConnectionReadException" or "ConnectionWriteException") return true;
        }
        return false;
    }
    private int _consecutiveLoginDrops; // counts LoggingIn→Disconnected mid-handshake drops
    private DateTime _lastHostSignalRecoveryUtc = DateTime.MinValue;
    // Windows fires NetworkAddressChanged on every mesh WiFi roam, IPv6 temp-address rotation,
    // WSL2/Docker adapter flap, etc. 90 s cooldown prevents back-to-back roams from each
    // triggering a proactive reconnect cycle — one check per roam cluster is enough.
    private static readonly TimeSpan HostSignalRecoveryCooldown = TimeSpan.FromSeconds(90);
    private readonly bool _powerEventsSubscribed;
    private bool _disposed;

    public ConnectionLifecycleState CurrentState => _state;
    public bool AutoReconnectEnabled { get; set; }

    // ── ctor ─────────────────────────────────────────────────────────────
    public ConnectionLifecycleService(
        ILogger<ConnectionLifecycleService> logger,
        ISoulseekAdapter soulseek,
        IEventBus eventBus)
    {
        _logger    = logger;
        _soulseek  = soulseek;
        _eventBus  = eventBus;

        _stateChangedSub = _eventBus
            .GetEvent<SoulseekStateChangedEvent>()
            .Subscribe(OnSoulseekStateChanged);

        _kickedSub = _eventBus
            .GetEvent<SoulseekConnectionStatusEvent>()
            .Subscribe(OnSoulseekConnectionStatus);

        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;

        if (OperatingSystem.IsWindows())
        {
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            _powerEventsSubscribed = true;
        }
    }

    // ── public API ───────────────────────────────────────────────────────

    public async Task RequestConnectAsync(
        string? password,
        string? correlationId = null,
        CancellationToken ct = default)
    {
        // Reject immediately while in cooldown — caller must wait
        if (_state == ConnectionLifecycleState.CoolingDown)
        {
            var remaining = _coolingUntilUtc - DateTime.UtcNow;
            if (remaining > TimeSpan.Zero)
            {
                _logger.LogWarning(
                    "Lifecycle: connect request rejected — CoolingDown ({Remaining:F0}s remaining). corr={Corr}",
                    remaining.TotalSeconds, correlationId ?? "-");
                return;
            }

            TryTransition(ConnectionLifecycleState.Disconnected, "cooldown expired (manual reconnect)", correlationId);
        }

        await _commandLock.WaitAsync(ct);
        try
        {
            if (_state is ConnectionLifecycleState.LoggedIn)
            {
                _logger.LogDebug("Lifecycle: already LoggedIn — ignoring connect request. corr={Corr}", correlationId ?? "-");
                return;
            }

            if (_state is ConnectionLifecycleState.Connecting or ConnectionLifecycleState.LoggingIn)
            {
                _logger.LogDebug(
                    "Lifecycle: connect already in progress ({State}) — ignoring. corr={Corr}",
                    _state, correlationId ?? "-");
                return;
            }

            if (!string.IsNullOrEmpty(password))
                _lastPassword = password;

            _manualDisconnect = false;
            _kickedByServer = false;
            TryTransition(ConnectionLifecycleState.Connecting, "connect requested", correlationId);

            try
            {
                using var linkedConnectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var previousConnectCts = Interlocked.Exchange(ref _activeConnectCts, linkedConnectCts);
                previousConnectCts?.Cancel();

                await _soulseek.ConnectAsync(_lastPassword, linkedConnectCts.Token);

                if (ReferenceEquals(_activeConnectCts, linkedConnectCts))
                {
                    Interlocked.Exchange(ref _activeConnectCts, null);
                }
                // Successful connection — state is advanced by the SoulseekStateChangedEvent
                // handler; no explicit transition needed here.
            }
            catch (OperationCanceledException)
            {
                Interlocked.Exchange(ref _activeConnectCts, null);
                var cancelledByCaller = ct.IsCancellationRequested;
                TryTransition(
                    ConnectionLifecycleState.Disconnected,
                    cancelledByCaller ? "connect cancelled" : "connect interrupted",
                    correlationId);

                if (cancelledByCaller)
                    throw;

                _logger.LogInformation(
                    "Lifecycle: connect attempt interrupted by connection state change. corr={Corr}",
                    correlationId ?? "-");
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _activeConnectCts, null);
                var isLoginRejected = ex is LoginRejectedException;
                if (isLoginRejected)
                {
                    // Invalid credentials are not a transient network failure.
                    // Suppress reconnect looping until the user explicitly retries.
                    _manualDisconnect = true;
                }
                else if (_inLoginConflict && IsNetworkFailure(ex))
                {
                    // #329: the server didn't answer — that's the network, not a competing login. Leave the
                    // login-conflict path so the normal network backoff (and its wording) applies.
                    _inLoginConflict = false;
                    _logger.LogInformation("[LIFECYCLE] Reconnect failed at the network level ({Reason}); no longer treating this as a login conflict.", ex.Message);
                }

                _logger.LogError(
                    ex,
                    "Lifecycle: ConnectAsync failed. reason={Reason} correlationId={CorrelationId}",
                    ex.Message,
                    correlationId ?? "-");
                // Guard: only transition if we haven't already moved to LoggedIn/CoolingDown
                if (_state is ConnectionLifecycleState.Connecting or ConnectionLifecycleState.LoggingIn)
                    TryTransition(
                        ConnectionLifecycleState.Disconnected,
                        isLoginRejected ? $"login rejected: {ex.Message}" : $"connect failed: {ex.Message}",
                        correlationId);
            }
        }
        finally
        {
            _commandLock.Release();
        }
    }

    public async Task RequestDisconnectAsync(string reason, string? correlationId = null)
    {
        NotifyManualDisconnect();

        if (_state is not (ConnectionLifecycleState.LoggedIn
                        or ConnectionLifecycleState.Connecting
                        or ConnectionLifecycleState.LoggingIn
                        or ConnectionLifecycleState.CoolingDown))
        {
            // Already disconnecting/disconnected
            return;
        }

        TryTransition(ConnectionLifecycleState.Disconnecting, reason, correlationId);
        await _soulseek.DisconnectAsync();
    }

    public void NotifyManualDisconnect()
    {
        _manualDisconnect = true;
        CancelActiveConnectAttempt("manual disconnect");
    }

    // ── Soulseek event callbacks ──────────────────────────────────────────

    private void OnSoulseekStateChanged(SoulseekStateChangedEvent evt)
    {
        var raw = evt.State;
        var isLoggedIn = evt.IsLoggedIn ?? raw.Contains("LoggedIn", StringComparison.OrdinalIgnoreCase);
        var isDisconnecting = evt.IsDisconnecting ?? raw.Contains("Disconnecting", StringComparison.OrdinalIgnoreCase);
        var isDisconnected = evt.IsDisconnected ?? raw.Contains("Disconnected", StringComparison.OrdinalIgnoreCase);
        var isConnecting = evt.IsConnecting ?? raw.Contains("Connecting", StringComparison.OrdinalIgnoreCase);
        var isLoggingIn = evt.IsLoggingIn
            ?? (raw.Contains("LoggingIn", StringComparison.OrdinalIgnoreCase)
             || (raw.Contains("Connected", StringComparison.OrdinalIgnoreCase)
                 && !raw.Contains("Disconnecting", StringComparison.OrdinalIgnoreCase)
                 && !raw.Contains("Disconnected", StringComparison.OrdinalIgnoreCase)));

        if (isLoggedIn)
        {
            var wasLoggedIn = _state == ConnectionLifecycleState.LoggedIn;
            TryTransition(ConnectionLifecycleState.LoggedIn, "soulseek reported LoggedIn");

            if (!wasLoggedIn)
            {
                // Successful (re)connect — reset all counters including login-throttle tracker
                _reconnectRetryCount  = 0;
                _quickRetryCount      = 0;
                _inLoginConflict      = false;
                _consecutiveLoginDrops = 0;
            }
        }
        else if (isDisconnecting)
        {
            if (_kickedByServer && _state == ConnectionLifecycleState.CoolingDown)
                return;

            TryTransition(
                ConnectionLifecycleState.Disconnecting,
                ComposeDisconnectReason("soulseek reported Disconnecting", consume: false));
        }
        else if (isDisconnected)
        {
            if (_kickedByServer && _state == ConnectionLifecycleState.CoolingDown)
            {
                Interlocked.Exchange(ref _lastDisconnectStatusReason, null);
                return;
            }

            // Include Disconnecting: an unplanned server drop fires Disconnecting then Disconnected
            // in rapid succession, so by the time we reach isDisconnected the state has already
            // moved to Disconnecting — excluding it means the reconnect loop never fires.
            var wasLoggingIn = _state is ConnectionLifecycleState.LoggingIn;
            var wasActive    = _state is ConnectionLifecycleState.LoggedIn
                                      or ConnectionLifecycleState.LoggingIn
                                      or ConnectionLifecycleState.Connecting
                                      or ConnectionLifecycleState.Disconnecting;

            TryTransition(
                ConnectionLifecycleState.Disconnected,
                ComposeDisconnectReason("soulseek reported Disconnected", consume: true));

            // Detect server-side login throttling: repeated drops during the login handshake
            // (LoggingIn → Disconnected) with no session established. This is distinct from
            // UNKNOWN_UNPLANNED_DROP_LOGGED_IN (session eviction) and requires a longer pause
            // so we stop flooding a server that is already rejecting our handshake.
            if (wasLoggingIn && !_inLoginConflict)
            {
                _consecutiveLoginDrops++;
                if (_consecutiveLoginDrops >= LoginThrottleDropThreshold)
                {
                    // Progressive: 2 min → 4 min → 6 min … capped at 10 min
                    int cooldownSecs = Math.Min(
                        LoginThrottleCooldownSeconds * (_consecutiveLoginDrops - LoginThrottleDropThreshold + 1),
                        LoginThrottleMaxCooldownSecs);
                    _coolingUntilUtc = DateTime.UtcNow.AddSeconds(cooldownSecs);
                    _logger.LogWarning(
                        "[LIFECYCLE] Server-side login throttle detected ({Count} consecutive mid-handshake drops). Backing off {Secs}s before next attempt.",
                        _consecutiveLoginDrops, cooldownSecs);
                    _eventBus.Publish(new NotificationEvent(
                        "Connection Throttled",
                        $"Soulseek server is rate-limiting login attempts ({_consecutiveLoginDrops}×). ORBIT will retry in {cooldownSecs / 60} min.",
                        NotificationType.Warning,
                        TimeSpan.FromSeconds(10)));
                }
            }

            if (wasActive && AutoReconnectEnabled && !_manualDisconnect && !_kickedByServer)
            {
                CancelActiveConnectAttempt("soulseek reported disconnected");
                StartAutoReconnectLoop(correlationId: null);
            }
        }
        else if (isConnecting)
        {
            TryTransition(ConnectionLifecycleState.Connecting, "soulseek reported Connecting");
        }
        else if (isLoggingIn)
        {
            TryTransition(ConnectionLifecycleState.LoggingIn, "soulseek reported Connected/LoggingIn");
        }
        else if (!evt.IsConnected)
        {
            var wasActive = _state is ConnectionLifecycleState.LoggedIn
                                   or ConnectionLifecycleState.LoggingIn
                                   or ConnectionLifecycleState.Connecting
                                   or ConnectionLifecycleState.Disconnecting;

            TryTransition(
                ConnectionLifecycleState.Disconnected,
                ComposeDisconnectReason("soulseek reported not connected", consume: true));

            if (wasActive && AutoReconnectEnabled && !_manualDisconnect && !_kickedByServer)
            {
                CancelActiveConnectAttempt("soulseek reported not connected");
                StartAutoReconnectLoop(correlationId: null);
            }
        }
    }

    private void CancelActiveConnectAttempt(string reason)
    {
        var activeCts = Interlocked.Exchange(ref _activeConnectCts, null);
        if (activeCts == null)
            return;

        if (!activeCts.IsCancellationRequested)
        {
            _logger.LogInformation("Lifecycle: cancelling in-flight connect attempt. reason={Reason}", reason);
            activeCts.Cancel();
        }

        activeCts.Dispose();
    }

    private void OnSoulseekConnectionStatus(SoulseekConnectionStatusEvent evt)
    {
        if (string.Equals(evt.Status, "connected", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Exchange(ref _lastDisconnectStatusReason, null);
            return;
        }

        if (string.Equals(evt.Status, "disconnecting", StringComparison.OrdinalIgnoreCase)
         || string.Equals(evt.Status, "disconnected", StringComparison.OrdinalIgnoreCase)
         || string.Equals(evt.Status, "kicked", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(evt.Reason))
            {
                Interlocked.Exchange(ref _lastDisconnectStatusReason, evt.Reason);
            }
        }

        // UNKNOWN_UNPLANNED_DROP_LOGGED_IN arrives as status="disconnecting" with the drop code
        // in the reason — the Soulseek.NET library never sends status="kicked" for this case.
        // Detect it here and arm the cooldown so the reconnect loop doesn't immediately ping-pong
        // with whatever competing session just evicted us.
        var isLoginConflict = !string.IsNullOrWhiteSpace(evt.Reason)
            && evt.Reason.Contains("UNKNOWN_UNPLANNED_DROP_LOGGED_IN", StringComparison.Ordinal);

        if (isLoginConflict)
        {
            var now = DateTime.UtcNow;
            _evictionCount = now - _lastEvictionUtc > EvictionWindow ? 1 : _evictionCount + 1;
            _lastEvictionUtc = now;
        }

        if (isLoginConflict && !_inLoginConflict)
        {
            _inLoginConflict = true;
            _coolingUntilUtc = DateTime.UtcNow.AddSeconds(KickCooldownSeconds);
            _logger.LogWarning("[LIFECYCLE] Session evicted by competing login (UNKNOWN_UNPLANNED_DROP_LOGGED_IN). Cooldown {Secs}s armed.", KickCooldownSeconds);
            _eventBus.Publish(new NotificationEvent(
                "Session Conflict",
                "Another Soulseek session is competing for your account. Close other Soulseek apps — ORBIT will retry automatically.",
                NotificationType.Warning,
                TimeSpan.FromSeconds(12)));
        }

        if (!string.Equals(evt.Status, "kicked", StringComparison.OrdinalIgnoreCase))
            return;

        _kickedByServer = true;
        _coolingUntilUtc = DateTime.UtcNow.AddSeconds(KickCooldownSeconds);
        CancelActiveConnectAttempt("kicked from server");
        TryTransition(
            ConnectionLifecycleState.CoolingDown,
            "kicked from server (another Soulseek client may have signed in with your account)");
        _eventBus.Publish(new NotificationEvent(
            "Disconnected from Soulseek",
            "You were kicked from the Soulseek server — usually because another app signed in with the same account. Auto-reconnect is paused; reconnect manually when ready.",
            NotificationType.Warning,
            TimeSpan.FromSeconds(15)));
    }

    private string ComposeDisconnectReason(string fallback, bool consume)
    {
        string? detail = consume
            ? Interlocked.Exchange(ref _lastDisconnectStatusReason, null)
            : Interlocked.CompareExchange(ref _lastDisconnectStatusReason, null, null);

        return string.IsNullOrWhiteSpace(detail) ? fallback : $"{fallback}: {detail}";
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs args)
        => TriggerHostSignalRecovery("host network interface changed");

    [SupportedOSPlatform("windows")]
    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode == PowerModes.Resume)
        {
            TriggerHostSignalRecovery("system resumed from sleep/hibernate");
        }
        else if (args.Mode == PowerModes.Suspend)
        {
            TriggerHostSignalRecovery("system entering sleep/hibernate");
        }
    }

    private void TriggerHostSignalRecovery(string reason)
    {
        if (_disposed || _manualDisconnect || _kickedByServer)
            return;

        var now = DateTime.UtcNow;
        var previous = _lastHostSignalRecoveryUtc;
        if (previous != DateTime.MinValue && now - previous < HostSignalRecoveryCooldown)
            return;

        _lastHostSignalRecoveryUtc = now;
        _ = Task.Run(async () =>
        {
            try { await ForceDisconnectAndRecoverAsync(reason); }
            catch (Exception ex) { _logger.LogError(ex, "Unhandled error in ForceDisconnectAndRecoverAsync"); }
        });
    }

    private async Task ForceDisconnectAndRecoverAsync(string reason)
    {
        // Stabilization delay: many NetworkAddressChanged events are transient
        // (IPv6 temp-address rotation, WSL2 adapter flap). If the connection survives
        // this window it almost certainly doesn't need a reconnect cycle.
        await Task.Delay(5_000);

        await _commandLock.WaitAsync();
        try
        {
            if (_disposed || _manualDisconnect)
                return;

            if (_state is ConnectionLifecycleState.Disconnected or ConnectionLifecycleState.Disconnecting)
                return;

            // Connection survived the stabilization window — nothing to do.
            if (_soulseek.IsLoggedIn)
            {
                _logger.LogInformation(
                    "Lifecycle: host signal ({Reason}) suppressed — Soulseek connection still alive after stabilization delay.",
                    reason);
                return;
            }

            _logger.LogWarning(
                "Lifecycle: host signal detected ({Reason}). Proactively severing Soulseek connection for clean reconnect.",
                reason);

            CancelActiveConnectAttempt($"host signal: {reason}");

            TryTransition(ConnectionLifecycleState.Disconnecting, $"host signal: {reason}", correlationId: "host-signal");

            try
            {
                await _soulseek.DisconnectAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Lifecycle: proactive disconnect encountered an error after host signal ({Reason})", reason);
            }

            TryTransition(ConnectionLifecycleState.Disconnected, $"host signal reset: {reason}", correlationId: "host-signal");

            if (AutoReconnectEnabled && !_manualDisconnect && !_kickedByServer)
            {
                StartAutoReconnectLoop("host-signal");
            }
        }
        finally
        {
            _commandLock.Release();
        }
    }

    // ── auto-reconnect loop ───────────────────────────────────────────────

    private void StartAutoReconnectLoop(string? correlationId)
    {
        if (Interlocked.CompareExchange(ref _reconnectLoopActive, 1, 0) != 0)
            return; // loop already running

        _ = Task.Run(async () =>
        {
            try
            {
                while (_state != ConnectionLifecycleState.LoggedIn
                    && AutoReconnectEnabled
                    && !_manualDisconnect
                    && !_kickedByServer)
                {
                    // Wait out any active cooldown
                    if (_state == ConnectionLifecycleState.CoolingDown)
                    {
                        var remaining = _coolingUntilUtc - DateTime.UtcNow;
                        if (remaining > TimeSpan.Zero)
                        {
                            _logger.LogInformation(
                                "Lifecycle: cooldown active, waiting {Secs:F0}s before retry.",
                                remaining.TotalSeconds);
                            await Task.Delay(remaining);
                        }
                        continue;
                    }

                    // Respect eviction cooldown even when state is Disconnected — prevents
                    // immediate ping-pong with a competing Soulseek session after LOGGED_IN drop.
                    if (_inLoginConflict)
                    {
                        var evictionCooldown = _coolingUntilUtc - DateTime.UtcNow;
                        if (evictionCooldown > TimeSpan.Zero)
                        {
                            _logger.LogInformation(
                                "Lifecycle: login-conflict cooldown active, waiting {Secs:F0}s before retry.",
                                evictionCooldown.TotalSeconds);
                            await Task.Delay(evictionCooldown);
                        }

                        // Escalate after 3 consecutive failures — the competing session is still active
                        if (_evictionCount >= EvictionEscalationThreshold && _inLoginConflict)
                        {
                            _coolingUntilUtc = DateTime.UtcNow.AddSeconds(300);
                            _logger.LogWarning("[LIFECYCLE] Persistent session conflict — {Count} evictions. Extended cooldown 300s.", _evictionCount);
                            _eventBus.Publish(new NotificationEvent(
                                "Persistent Session Conflict",
                                $"ORBIT keeps getting evicted ({_evictionCount}×). Check for Soulseek running on another device or phone. Retrying in 5 min.",
                                NotificationType.Warning,
                                TimeSpan.FromSeconds(15)));
                            await Task.Delay(300_000);
                        }
                    }

                    _reconnectRetryCount++;
                    bool isQuick = _quickRetryCount < MaxQuickRetries;
                    int baseMs   = isQuick ? QuickRetryBaseMs : CalculateBackoffMs(_reconnectRetryCount);
                    int jitterMs = (int)(baseMs * JitterFraction * (_rng.NextDouble() * 2.0 - 1.0));
                    int delayMs  = Math.Max(1_000, baseMs + jitterMs);

                    if (isQuick) _quickRetryCount++;

                    _logger.LogInformation(
                        "Lifecycle: auto-reconnect #{Attempt} (quick={Quick}) scheduled in {Delay}ms. corr={Corr}",
                        _reconnectRetryCount, isQuick, delayMs, correlationId ?? "-");

                    await Task.Delay(delayMs);

                    if (_state == ConnectionLifecycleState.LoggedIn || !AutoReconnectEnabled || _manualDisconnect || _kickedByServer)
                        break;

                    // Wait for a usable network interface before hitting the server.
                    // Attempting to login while the network is down floods the server
                    // with TCP connections that stall in LoggingIn until the server closes them.
                    if (!NetworkInterface.GetIsNetworkAvailable())
                    {
                        _logger.LogInformation("Lifecycle: no network available — holding reconnect until connectivity returns.");
                        while (!NetworkInterface.GetIsNetworkAvailable() && AutoReconnectEnabled && !_manualDisconnect && !_kickedByServer)
                            await Task.Delay(2_000);
                        // Brief additional settle time after the adapter comes back
                        await Task.Delay(3_000);
                        _logger.LogInformation("Lifecycle: network restored — proceeding with reconnect.");
                        if (!AutoReconnectEnabled || _manualDisconnect || _kickedByServer) break;
                    }

                    await RequestConnectAsync(
                        _lastPassword,
                        correlationId ?? $"auto-reconnect-{_reconnectRetryCount}");
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Lifecycle: auto-reconnect loop encountered an error. reason={Reason} correlationId={CorrelationId}",
                    ex.Message,
                    correlationId ?? "-");
            }
            finally
            {
                Interlocked.Exchange(ref _reconnectLoopActive, 0);
            }
        });
    }

    // ── helpers ───────────────────────────────────────────────────────────

    private void TryTransition(
        ConnectionLifecycleState to,
        string reason,
        string? correlationId = null)
    {
        var from = _state;

        if (!ValidTransitions.Contains((from, to)))
        {
            _logger.LogDebug(
                "Lifecycle: skipping invalid transition {From} → {To} (reason={Reason}). corr={Corr}",
                from, to, reason, correlationId ?? "-");
            return;
        }

        _state = to;
        _logger.LogInformation(
            "Lifecycle: {From} → {To} | reason={Reason} corr={Corr}",
            from, to, reason, correlationId ?? "-");

        if (to == ConnectionLifecycleState.Disconnected)
        {
            ThreadPool.GetAvailableThreads(out var availableWorkers, out var availableIo);
            ThreadPool.GetMaxThreads(out var maxWorkers, out var maxIo);
            _logger.LogWarning(
                "[LIFECYCLE] Network state dropped to Disconnected. Diagnostics: {Reason}. ThreadPool={AvailW}/{MaxW} workers, {AvailIO}/{MaxIO} IO. AutoReconnect={AutoReconnect}.",
                reason,
                availableWorkers,
                maxWorkers,
                availableIo,
                maxIo,
                AutoReconnectEnabled);
        }

        _eventBus.Publish(new ConnectionLifecycleStateChangedEvent(
            Previous:      from.ToString(),
            Current:       to.ToString(),
            Reason:        reason,
            CorrelationId: correlationId));
    }

    /// <summary>
    /// Exponential backoff kicking in after the quick-retry budget is exhausted.
    /// 5 s × 2^(effective_attempt), capped at 120 s.
    /// </summary>
    private static int CalculateBackoffMs(int attempt)
    {
        var effectiveAttempt = Math.Max(0, attempt - MaxQuickRetries - 1);
        var seconds = 5.0 * Math.Pow(2.0, effectiveAttempt);
        return (int)Math.Min(seconds, 120.0) * 1_000;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        if (OperatingSystem.IsWindows() && _powerEventsSubscribed)
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        }
        _stateChangedSub.Dispose();
        _kickedSub.Dispose();
        CancelActiveConnectAttempt("lifecycle dispose");
        _commandLock.Dispose();
    }
}
