using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ReactiveUI;
using SLSKDONET.Data.Entities;
using SLSKDONET.Services.Audio;
using SLSKDONET.Services.Intake;
using SLSKDONET.Utils;
using SLSKDONET.Views;

namespace SLSKDONET.ViewModels.Intake;

/// <summary>One fact side by side: your copy vs the incoming file.</summary>
public sealed record IntakeCompareFact(string Label, string Mine, string Incoming, bool IncomingIsBetter, bool MineIsBetter);

/// <summary>
/// The comparison strip for a Better copy / Duplicate row (#653): the facts that decide a swap, what
/// your copy carries (playlists, cues), and A/B listening that flips between the two files at the
/// same musical moment (using the measured offset Replace would shift the cues by).
/// </summary>
public sealed class IntakeCompareViewModel : ReactiveObject, IDisposable
{
    private readonly IntakeRowViewModel _row;
    private readonly ILibraryPreviewPlayer? _preview;
    private readonly Func<IntakeRowViewModel, IntakeAction, Task> _choose;
    private readonly Action _close;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _loadCts = new();
    private int _disposed;
    private IntakeComparison? _comparison;
    private bool _isLoading = true;
    private string? _errorText;
    private bool? _playingIncoming; // null = nothing playing from this panel

    public IntakeCompareViewModel(IntakeRowViewModel row, ILibraryPreviewPlayer? preview,
        Func<IntakeRowViewModel, IntakeAction, Task> choose, Action close, ILogger logger)
    {
        _row = row;
        _preview = preview;
        _choose = choose;
        _close = close;
        _logger = logger;
        PlayMineCommand = new RelayCommand(() => Play(incoming: false), () => CanPlay);
        PlayIncomingCommand = new RelayCommand(() => Play(incoming: true), () => CanPlay);
        SwitchCommand = new RelayCommand(() => Play(incoming: _playingIncoming != true), () => CanPlay);
        UseIncomingCommand = new AsyncRelayCommand(() => ChooseAsync(IntakeAction.Replace), () => _row.CanChoose && _comparison != null);
        KeepMineCommand = new AsyncRelayCommand(() => ChooseAsync(IntakeAction.Skip), () => _row.CanChoose);
        CloseCommand = new RelayCommand(Close);
    }

    public IntakeRowViewModel Row => _row;
    public string TitleText => _row.TitleText;
    public string ReasonText => _row.ReasonText;

    public RelayCommand PlayMineCommand { get; }
    public RelayCommand PlayIncomingCommand { get; }
    public RelayCommand SwitchCommand { get; }
    public AsyncRelayCommand UseIncomingCommand { get; }
    public AsyncRelayCommand KeepMineCommand { get; }
    public RelayCommand CloseCommand { get; }

    public bool IsLoading { get => _isLoading; private set { this.RaiseAndSetIfChanged(ref _isLoading, value); RaiseAll(); } }
    public string? ErrorText { get => _errorText; private set { this.RaiseAndSetIfChanged(ref _errorText, value); this.RaisePropertyChanged(nameof(HasError)); } }
    public bool HasError => !string.IsNullOrEmpty(_errorText);
    public bool HasComparison => _comparison != null;

    public IReadOnlyList<IntakeCompareFact> Facts { get; private set; } = Array.Empty<IntakeCompareFact>();

    public string PlaylistsText => _comparison == null ? string.Empty
        : _comparison.Playlists.Count == 0 ? "Your copy isn't in any playlist."
        : $"Your copy is in {CountFormat.N(_comparison.Playlists.Count)} playlist" + (_comparison.Playlists.Count == 1 ? "" : "s") + ": "
          + string.Join(", ", System.Linq.Enumerable.Take(_comparison.Playlists, 5)) + (_comparison.Playlists.Count > 5 ? ", …" : "")
          + ". They follow the swap.";

    public string CuesText => _comparison == null ? string.Empty
        : _comparison.CueCount == 0 ? "No cues on your copy."
        : $"{CountFormat.N(_comparison.CueCount)} cue" + (_comparison.CueCount == 1 ? "" : "s") + " on your copy"
          + (Math.Abs(_comparison.OffsetSeconds) >= 0.001
              ? $": Replace shifts them {NumFormat.Ui($"{Math.Abs(_comparison.OffsetSeconds) * 1000:0}")} ms {(_comparison.OffsetSeconds > 0 ? "later" : "earlier")} to stay on the beat."
              : ": the files line up, they stay where they are.");

    public bool CanPlay => _preview != null && _comparison is { Existing.Exists: true, Incoming.Exists: true };
    public bool IsPlaying => _playingIncoming != null;
    public string NowPlayingText => _playingIncoming switch
    {
        true => "Playing: incoming",
        false => "Playing: your copy",
        null => string.Empty,
    };

    public async Task LoadAsync(IIntakeCompareService service)
    {
        var ct = _loadCts.Token;
        try
        {
            var result = await Task.Run(() => service.CompareAsync(_row.Id, ct), ct);
            if (ct.IsCancellationRequested) return;
            _comparison = result;
            if (_comparison == null) ErrorText = "This file has no match in your library to compare with.";
            else Facts = BuildFacts(_comparison);
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Intake: comparison cancelled for {Path}", _row.Item.SourcePath);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Intake: comparing {Path} failed", _row.Item.SourcePath);
            ErrorText = "Couldn't compare: " + ex.Message;
        }
        finally
        {
            if (!ct.IsCancellationRequested)
                IsLoading = false;
        }
    }

    internal static IReadOnlyList<IntakeCompareFact> BuildFacts(IntakeComparison c)
    {
        var mine = c.Existing;
        var inc = c.Incoming;
        static string Rate(IntakeCompareSide s) => s.SampleRate <= 0 ? "?"
            : NumFormat.Ui($"{s.SampleRate / 1000.0:0.#}") + " kHz" + (s.BitsPerSample > 0 ? $" / {s.BitsPerSample}-bit" : "");
        static string Cutoff(IntakeCompareSide s) => s.CutoffHz is double hz ? NumFormat.Ui($"{hz / 1000.0:0.0}") + " kHz" : "not checked";
        static string Length(IntakeCompareSide s) => s.DurationSeconds <= 0 ? "?" : $"{s.DurationSeconds / 60}:{s.DurationSeconds % 60:00}";

        return new List<IntakeCompareFact>
        {
            new("Format", mine.Format.ToUpperInvariant(), inc.Format.ToUpperInvariant(), false, false),
            new("Bitrate", mine.BitrateKbps > 0 ? $"{CountFormat.N(mine.BitrateKbps)} kbps" : "?", inc.BitrateKbps > 0 ? $"{CountFormat.N(inc.BitrateKbps)} kbps" : "?",
                inc.BitrateKbps > mine.BitrateKbps * 1.1, mine.BitrateKbps > inc.BitrateKbps * 1.1),
            new("Sample rate", Rate(mine), Rate(inc), false, false),
            // The real quality tell: where the highs stop (16 kHz = a 128 kbps source, ~20 kHz+ = full band).
            new("Highs reach", Cutoff(mine), Cutoff(inc),
                inc.CutoffHz is double a && mine.CutoffHz is double b && a > b + 500,
                inc.CutoffHz is double c1 && mine.CutoffHz is double d && d > c1 + 500),
            new("Size", mine.Exists ? NumFormat.Size(mine.SizeBytes) : "missing", inc.Exists ? NumFormat.Size(inc.SizeBytes) : "missing", false, false),
            new("Length", Length(mine), Length(inc), false, false),
        };
    }

    /// <summary>Starts one side; when a side is already playing, the other starts at the same moment.</summary>
    private void Play(bool incoming)
    {
        if (_preview == null || _comparison == null) return;
        double offset = _comparison.OffsetSeconds;
        double minePos;
        if (_playingIncoming is bool wasIncoming && _preview.PositionSeconds is double now)
            minePos = wasIncoming ? now - offset : now;
        else
            minePos = _comparison.Existing.DurationSeconds > 0 ? _comparison.Existing.DurationSeconds * 0.35 : 30;
        double start = Math.Max(0.01, incoming ? minePos + offset : minePos); // > 0: a deliberate seek, no hover delay
        try
        {
            _preview.RequestPreview(incoming ? _comparison.Incoming.Path : _comparison.Existing.Path, null, start);
            _playingIncoming = incoming;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Intake: A/B playback failed");
            ErrorText = "Couldn't play: " + ex.Message;
            _playingIncoming = null;
        }
        RaisePlaying();
    }

    /// <summary>The preview stopped (end of file, or another preview took over).</summary>
    internal void OnPreviewStopped(string? nowPlayingPath)
    {
        if (_comparison == null || _playingIncoming == null) return;
        var expected = _playingIncoming == true ? _comparison.Incoming.Path : _comparison.Existing.Path;
        if (!string.Equals(nowPlayingPath, expected, StringComparison.OrdinalIgnoreCase))
        {
            _playingIncoming = null;
            RaisePlaying();
        }
    }

    private async Task ChooseAsync(IntakeAction action)
    {
        _row.ShowAction(action);
        await _choose(_row, action);
        Close();
    }

    private void Close()
    {
        StopAndCancel();
        _close();
    }

    private void StopAndCancel()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { _loadCts.Cancel(); }
            catch (ObjectDisposedException) { /* intentional: already disposed during shutdown */ }
            _loadCts.Dispose();
        }
        if (_playingIncoming != null)
        {
            try { _preview?.StopPreview(); }
            catch (Exception ex) { _logger.LogWarning(ex, "Intake: stopping A/B playback failed"); }
            _playingIncoming = null;
        }
    }

    public void Dispose() => StopAndCancel();

    private void RaisePlaying()
    {
        this.RaisePropertyChanged(nameof(IsPlaying));
        this.RaisePropertyChanged(nameof(NowPlayingText));
    }

    private void RaiseAll()
    {
        this.RaisePropertyChanged(nameof(HasComparison));
        this.RaisePropertyChanged(nameof(Facts));
        this.RaisePropertyChanged(nameof(PlaylistsText));
        this.RaisePropertyChanged(nameof(CuesText));
        this.RaisePropertyChanged(nameof(CanPlay));
        PlayMineCommand.RaiseCanExecuteChanged();
        PlayIncomingCommand.RaiseCanExecuteChanged();
        SwitchCommand.RaiseCanExecuteChanged();
        UseIncomingCommand.RaiseCanExecuteChanged();
        KeepMineCommand.RaiseCanExecuteChanged();
    }
}
