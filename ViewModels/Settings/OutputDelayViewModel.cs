using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using SLSKDONET.Configuration;
using SLSKDONET.Services;
using SLSKDONET.Services.Audio;
using SLSKDONET.Views; // RelayCommand

namespace SLSKDONET.ViewModels.Settings;

/// <summary>
/// Settings → Playback → Output delay. Bluetooth headphones and speakers play sound late, so the
/// playhead runs ahead of what you hear. The delay is saved per output device and the player shows
/// the playhead that much later. "Measure" plays a click track on that device; you tap on each
/// click you hear and the delay is where your taps land.
/// </summary>
public sealed class OutputDelayViewModel : INotifyPropertyChanged, IDisposable
{
    public const double ClickPeriodSeconds = 0.8; // 75 BPM: room for delays up to 600 ms

    private readonly AppConfig _config;
    private readonly Func<bool> _save;
    private readonly Func<string> _resolveDeviceKey;
    private readonly Func<IAudioPlayerService?> _player;
    private readonly Func<IClickTrackPlayer> _createClickTrack;
    private readonly TapLatencyEstimator _estimator = new(ClickPeriodSeconds);
    private IClickTrackPlayer? _clickTrack;
    private string _deviceName;
    private bool _isMeasuring;
    private string? _errorText;

    public OutputDelayViewModel(
        AppConfig config,
        Func<bool> save,
        Func<string> resolveDeviceKey,
        Func<IAudioPlayerService?> player,
        Func<IClickTrackPlayer> createClickTrack)
    {
        _config = config;
        _save = save;
        _resolveDeviceKey = resolveDeviceKey;
        _player = player;
        _createClickTrack = createClickTrack;
        _deviceName = SafeResolveDevice();

        MeasureCommand = new RelayCommand(StartMeasuring);
        TapCommand = new RelayCommand(Tap, () => IsMeasuring);
        UseResultCommand = new RelayCommand(UseResult, () => MeasuredDelayMs.HasValue);
        CancelCommand = new RelayCommand(CancelMeasuring);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ICommand MeasureCommand { get; }
    public ICommand TapCommand { get; }
    public ICommand UseResultCommand { get; }
    public ICommand CancelCommand { get; }

    /// <summary>The output device the delay applies to.</summary>
    public string DeviceName
    {
        get => _deviceName;
        private set => Set(ref _deviceName, value);
    }

    /// <summary>The delay saved for <see cref="DeviceName"/>, in milliseconds (0 = none).</summary>
    public int DelayMs
    {
        get => OutputDelaySettings.Get(_config.OutputDelays, DeviceName);
        set
        {
            int clamped = Math.Clamp(value, 0, OutputDelaySettings.MaxDelayMs);
            if (clamped == DelayMs) return;
            _config.OutputDelays = OutputDelaySettings.Set(_config.OutputDelays, DeviceName, clamped);
            _save();
            ApplyToPlayer();
            OnPropertyChanged();
        }
    }

    /// <summary>The panel with the Tap button and result is open.</summary>
    public bool IsPanelOpen => IsMeasuring || MeasuredDelayMs.HasValue || HasError;

    /// <summary>Clicks are playing and taps are being counted.</summary>
    public bool IsMeasuring
    {
        get => _isMeasuring;
        private set
        {
            if (!Set(ref _isMeasuring, value)) return;
            OnPropertyChanged(nameof(IsPanelOpen));
            (TapCommand as RelayCommand)?.RaiseCanExecuteChanged();
        }
    }

    public int TotalTaps => TapLatencyEstimator.WarmupTaps + TapLatencyEstimator.RequiredTaps;

    public int TapsDone { get; private set; }

    public string TapProgressText => $"{TapsDone} of {TotalTaps} taps";

    /// <summary>0–1, for the progress bar under the Tap button.</summary>
    public double TapProgress => TotalTaps == 0 ? 0 : Math.Min(1.0, TapsDone / (double)TotalTaps);

    public int? MeasuredDelayMs => _estimator.DelayMs;

    public bool HasMeasurement => MeasuredDelayMs.HasValue;

    public string ResultText => _estimator.DelayMs is int ms && _estimator.SpreadMs is double spread
        ? _estimator.IsTrusted
            ? $"Measured {ms} ms. Your taps were within ±{spread:0} ms of each other."
            : $"Measured {ms} ms, but your taps were uneven (±{spread:0} ms). Measure again for a value you can trust."
        : string.Empty;

    public string UseResultLabel => MeasuredDelayMs is int ms ? $"Use {ms} ms" : "Use";

    public string? ErrorText
    {
        get => _errorText;
        private set
        {
            if (!Set(ref _errorText, value)) return;
            OnPropertyChanged(nameof(HasError));
            OnPropertyChanged(nameof(IsPanelOpen));
        }
    }

    public bool HasError => !string.IsNullOrEmpty(ErrorText);

    /// <summary>Call when the output device or driver changed in Settings.</summary>
    public void RefreshDevice()
    {
        CancelMeasuring();
        DeviceName = SafeResolveDevice();
        OnPropertyChanged(nameof(DelayMs));
    }

    private void StartMeasuring()
    {
        CancelMeasuring();
        DeviceName = SafeResolveDevice();
        OnPropertyChanged(nameof(DelayMs));

        // Clicks over music can't be told apart.
        var player = _player();
        if (player?.IsPlaying == true) player.Pause();

        var clickTrack = _createClickTrack();
        try
        {
            clickTrack.Start();
        }
        catch (Exception ex)
        {
            clickTrack.Dispose();
            Serilog.Log.Warning(ex, "[OutputDelay] Could not play the test clicks on {Device}", DeviceName);
            ErrorText = $"Could not play the test clicks on {DeviceName}: {ex.Message}";
            return;
        }
        _clickTrack = clickTrack;
        IsMeasuring = true;
    }

    private void Tap()
    {
        if (!IsMeasuring || _clickTrack == null) return;
        _estimator.AddTap(_clickTrack.ClockSeconds);
        TapsDone++;
        OnPropertyChanged(nameof(TapsDone));
        OnPropertyChanged(nameof(TapProgressText));
        OnPropertyChanged(nameof(TapProgress));
        if (_estimator.HasResult)
        {
            StopClicks();
            IsMeasuring = false;
            RaiseResultChanged();
        }
    }

    private void UseResult()
    {
        if (MeasuredDelayMs is not int ms) return;
        DelayMs = ms;
        ResetMeasurement();
    }

    private void CancelMeasuring()
    {
        StopClicks();
        IsMeasuring = false;
        ResetMeasurement();
    }

    private void ResetMeasurement()
    {
        _estimator.Reset();
        TapsDone = 0;
        ErrorText = null;
        OnPropertyChanged(nameof(TapsDone));
        OnPropertyChanged(nameof(TapProgressText));
        OnPropertyChanged(nameof(TapProgress));
        RaiseResultChanged();
    }

    private void RaiseResultChanged()
    {
        OnPropertyChanged(nameof(MeasuredDelayMs));
        OnPropertyChanged(nameof(HasMeasurement));
        OnPropertyChanged(nameof(ResultText));
        OnPropertyChanged(nameof(UseResultLabel));
        OnPropertyChanged(nameof(IsPanelOpen));
        (UseResultCommand as RelayCommand)?.RaiseCanExecuteChanged();
    }

    private void StopClicks()
    {
        var clickTrack = _clickTrack;
        _clickTrack = null;
        clickTrack?.Dispose();
    }

    private void ApplyToPlayer()
    {
        try
        {
            _player()?.RefreshOutputDelay();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "[OutputDelay] Could not apply the output delay to the player");
        }
    }

    private string SafeResolveDevice()
    {
        try
        {
            return _resolveDeviceKey();
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "[OutputDelay] Could not resolve the output device");
            return _config.AudioOutputDeviceName ?? "System default";
        }
    }

    public void Dispose() => StopClicks();

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
